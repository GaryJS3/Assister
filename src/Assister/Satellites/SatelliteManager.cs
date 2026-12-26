using System.Collections.Concurrent;
using Assister.Contracts;
using Assister.Diagnostics;
using Assister.Voice;
using System.Runtime.CompilerServices;

namespace Assister.Satellites;

public sealed record SatelliteEvent(string Type, string? Text = null, Guid? SessionId = null, Guid? ConversationId = null);
public sealed record VoiceTriggerDetails(string? Trigger, double? WakeScore, double? WakeThreshold, double? NoiseFloor);
public sealed record VoiceActivation(string TransportSessionId, string? WakeWord, DateTimeOffset ReceivedAt,
    bool AcknowledgementOnly = false, VoiceTriggerDetails? Details = null);
public interface IVoiceActivationContext
{
    VoiceActivation? Activation { get; }
}
public interface ISatelliteConnection
{
    string SatelliteId { get; }
    string Name { get; }
    string? Area { get; }
    IAsyncEnumerable<AudioChunk> ReceiveAudioAsync(CancellationToken CancellationToken);
    Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Audio, CancellationToken CancellationToken);
    Task SendEventAsync(SatelliteEvent Event, CancellationToken CancellationToken);
}

// Implement only when SendAudioAsync starts physical playback before its source completes.
public interface IStreamingAudioPlayback
{
    bool SupportsStreamingPlayback { get; }
}

public sealed class SatelliteManager
{
    public sealed class AnnouncementBroadcast
    {
        internal readonly object Gate = new();
        internal Guid Occurrence = Guid.NewGuid();
        internal bool Acknowledged;
    }
    private readonly DiagnosticSanitizer Sanitizer;
    private readonly ToneCatalog? Tones;
    private readonly TimeProvider Clock;
    private readonly AlertLedger? Ledger;
    public SatelliteManager(IConfiguration? Configuration = null, ToneCatalog? Tones = null, TimeProvider? Clock = null, AlertLedger? Ledger = null)
    {
        Sanitizer = new(Configuration);
        this.Tones = Tones;
        this.Clock = Clock ?? TimeProvider.System;
        this.Ledger = Ledger;
    }
    private readonly ConcurrentDictionary<string, ISatelliteConnection> Connections = new();
    private readonly ConcurrentDictionary<string, Guid> Sessions = new();
    private sealed class RepeatingAnnouncement(string Satellite, string Text, AlertTarget? Target, AnnouncementImportance Importance, Guid? NotificationId = null, AnnouncementBroadcast? Broadcast = null)
    {
        public string Id { get; } = Satellite;
        public AlertTarget? Target { get; } = Target;
        public Guid Playback;
        public string Text { get; } = Text;
        public AnnouncementImportance Importance { get; } = Importance;
        public Guid? NotificationId { get; } = NotificationId;
        public AnnouncementBroadcast? Broadcast { get; } = Broadcast;
        public Guid Occurrence = Broadcast?.Occurrence ?? Guid.NewGuid();
        public bool Persisted;
        public AlertLedger.Payload Snapshot => new(Text, Target, Importance, NotificationId, Broadcast != null);
        public long NextTicks = long.MaxValue;
        public long ListenUntilTicks;
    }
    // Each occurrence owns its cadence. Only physical playback is exclusive per satellite.
    private readonly List<RepeatingAnnouncement> Announcements = [];
    // Populated before hosted services start. Only ReminderScheduler mutates this index afterwards.
    internal Dictionary<(string Reminder, long Due), AnnouncementBroadcast> ReminderBroadcasts { get; } = new();

    public void RestoreAlerts()
    {
        if (Ledger == null) return;
        var Broadcasts = new Dictionary<Guid, AnnouncementBroadcast>();
        lock (Announcements)
        {
            foreach (var (Occurrence, Id, Alert, Next) in Ledger.Load())
            {
                AnnouncementBroadcast? Broadcast = null;
                if (Alert.Broadcast)
                {
                    if (!Broadcasts.TryGetValue(Occurrence, out Broadcast))
                        Broadcasts[Occurrence] = Broadcast = new() { Occurrence = Occurrence };
                    if (Alert.Target is { ScheduleId: { } Source, DueAt: { } Due })
                        ReminderBroadcasts[(Source, Due)] = Broadcast;
                }
                Announcements.Add(new(Id, Alert.Text, Alert.Target, Alert.Importance, Alert.Notification, Broadcast)
                    { Occurrence = Occurrence, NextTicks = Next, Persisted = true });
            }
        }
    }

    private bool Persist(RepeatingAnnouncement Item, long? Next, bool Snooze = false)
    {
        if (Ledger?.Write(Item.Occurrence, Item.Id, Item.Snapshot, Next, !Item.Persisted, Snooze) == false)
        {
            Announcements.Remove(Item);
            return false;
        }
        Item.Persisted = Next.HasValue;
        return true;
    }

    internal string[] RingingReminderIds()
    {
        lock (Announcements)
            return Announcements.Where(Item => Item.Broadcast == null && Item.Target is { Kind: "reminder", ScheduleId: not null })
                .Select(Item => Item.Target!.ScheduleId!).Distinct().ToArray();
    }

    internal async Task ClearReminderAsync(string ScheduleId, CancellationToken Token, long? ExceptDue = null)
    {
        RepeatingAnnouncement[] Previous;
        lock (Announcements)
            Previous = Announcements.Where(Item => Item.Broadcast == null && Item.Target is { Kind: "reminder" } Target &&
                Target.ScheduleId == ScheduleId && Target.DueAt != ExceptDue).ToArray();
        foreach (var Item in Previous) await AcknowledgeOccurrenceAsync(Item, Token);
    }
    private readonly ConcurrentDictionary<Guid, Guid> NotificationSessions = new();
    public string[] PendingAnnouncementIds
    {
        get { lock (Announcements) return Announcements.Select(Item => Item.Id).Distinct().ToArray(); }
    }

    public async Task StopNotificationAsync(string Id, Guid NotificationId, CancellationToken Token)
    {
        Guid? Window = null;
        lock (Announcements)
        {
            foreach (var Item in Announcements.Where(Item => Item.Id == Id && Item.NotificationId == NotificationId).ToArray())
            {
                Persist(Item, null);
                if (Item.Playback != Guid.Empty && Item.ListenUntilTicks > 0) Window = Item.Playback;
                Announcements.Remove(Item);
            }
        }
        if (Window.HasValue && TryGet(Id, out var Connection) && Connection is OfficeOutput Office)
            await Office.SetWindowAsync(Window.Value, false, Token);
        var Session = Sessions.GetValueOrDefault(Id);
        if (NotificationSessions.TryGetValue(Session, out var Playing) && Playing == NotificationId)
            await StopPlaybackAsync(Id, Token, Session);
    }

    public bool IsAcknowledgementListening(string Id) => ListeningWindow(Id) != Guid.Empty;

    internal Guid ListeningWindow(string Id)
    {
        lock (Announcements)
        {
            var Latest = Announcements.LastOrDefault(Item => Item.Id == Id);
            return Latest != null && Latest.ListenUntilTicks > Clock.GetUtcNow().UtcTicks ? Latest.Playback : Guid.Empty;
        }
    }

    private bool ShouldListen(RepeatingAnnouncement Item)
    {
        lock (Announcements) return Announcements.Contains(Item) && Item.ListenUntilTicks > Clock.GetUtcNow().UtcTicks;
    }

    public Task CancelBroadcastAsync(AnnouncementBroadcast Broadcast, CancellationToken Token)
        => EndBroadcastAsync(Broadcast, null, Token);

    private async Task<bool> EndBroadcastAsync(AnnouncementBroadcast Broadcast, string? Source, CancellationToken Token,
        RepeatingAnnouncement? Expected = null, Guid? Window = null)
    {
        RepeatingAnnouncement[] Recipients;
        lock (Broadcast.Gate)
        {
            lock (Announcements)
            {
                if (Expected != null && (!Announcements.Contains(Expected) || !ValidWindow(Expected.Id, Window))) return false;
                Recipients = Announcements.Where(Item => Item.Broadcast == Broadcast).ToArray();
                if (Recipients.Length > 0) Persist(Recipients[0], null);
                ConsumeWindow(Window);
                Broadcast.Acknowledged = true;
                Announcements.RemoveAll(Item => Item.Broadcast == Broadcast);
            }
        }
        foreach (var Item in Recipients)
        {
            Record(Item.Id, Source == null ? "Broadcast occurrence superseded or cancelled" : "Broadcast announcement acknowledged", Source);
            if (Item.Playback != Guid.Empty && Sessions.GetValueOrDefault(Item.Id) == Item.Playback)
                await StopPlaybackAsync(Item.Id, Token, Item.Playback);
            else if (TryGet(Item.Id, out var Output) && Output is OfficeOutput Office)
                await Office.SetWindowAsync(Item == Expected ? Window ?? Item.Playback : Item.Playback, false, Token);
            else if (!IsBusy(Item.Id) && !IsAcknowledgementListening(Item.Id) &&
                TryGet(Item.Id, out var Peer) && Peer is IAcknowledgementListener Listener)
                await Listener.StopAcknowledgementListeningAsync(Token);
        }
        return true;
    }

    public async Task<int> AcknowledgePendingAsync(CancellationToken Token)
    {
        RepeatingAnnouncement[] Snapshot;
        lock (Announcements) Snapshot = Announcements.ToArray();
        var Count = 0;
        foreach (var Item in Snapshot)
            if (await AcknowledgeOccurrenceAsync(Item, Token)) Count++;
        return Count;
    }

    internal Task<bool> HandleAlertWindowAsync(string Id, string Text, CancellationToken Token, Guid? Window = null)
        => SnoozeCommand.TryParse(Text, out var Duration, out var Target)
            ? SnoozeAsync(Id, Duration, Token, Target, Window)
            : AcknowledgeAsync(Id, Text, Token, Window);

    private bool ValidWindow(string Id, Guid? Window) => Window == null ||
        Window != Guid.Empty && ListeningWindow(Id) == Window;

    // A named dismissal can refer to an older alert. Still close the window
    // that supplied the transcript so a queued second "stop" cannot clear another.
    private void ConsumeWindow(Guid? Window)
    {
        if (Window != null && Announcements.Find(Item => Item.Playback == Window) is { } Heard)
            Heard.ListenUntilTicks = 0;
    }

    private RepeatingAnnouncement? SelectAlert(string Id, AlertDismissal Command)
    {
        if (Command.Name == null && Command.Kind == null) return Announcements.LastOrDefault(Alert => Alert.Id == Id);
        var Matches = Announcements.Where(Alert => Alert.Id == Id && Command.Matches(Alert.Target)).Take(2).ToArray();
        return Matches.Length == 1 ? Matches[0] : null;
    }

    public async Task<bool> SnoozeAsync(string Id, TimeSpan Duration, CancellationToken Token,
        AlertTarget? Target = null, Guid? Window = null)
    {
        if (Duration < TimeSpan.FromSeconds(1) || Duration > TimeSpan.FromDays(1)) return false;
        RepeatingAnnouncement? Item;
        lock (Announcements)
        {
            if (!ValidWindow(Id, Window)) return false;
            Item = SelectAlert(Id, new(Target?.Kind, string.IsNullOrEmpty(Target?.Name) ? null : AlertDismissal.Normalize(Target.Name)));
            if (Item == null) return false;
            var Next = Clock.GetUtcNow().Add(Duration).UtcTicks;
            if (!Persist(Item, Next, Snooze: true)) return false;
            ConsumeWindow(Window);
            Item.NextTicks = Next;
            Item.ListenUntilTicks = 0;
        }
        Record(Id, "Announcement snoozed");
        await CloseWindowAsync(Item, Window, Token);
        return true;
    }

    public Task<bool> AcknowledgeAsync(string Id, string Text, CancellationToken Token, Guid? Window = null)
    {
        var Command = AlertDismissal.Parse(Text);
        if (Command == null) return Task.FromResult(false);
        RepeatingAnnouncement? Item;
        lock (Announcements) Item = SelectAlert(Id, Command);
        return Item == null ? Task.FromResult(false) : AcknowledgeOccurrenceAsync(Item, Token, Window);
    }

    private async Task<bool> AcknowledgeOccurrenceAsync(RepeatingAnnouncement Item, CancellationToken Token, Guid? Window = null)
    {
        if (Item.Broadcast is { } Broadcast) return await EndBroadcastAsync(Broadcast, Item.Id, Token, Item, Window);
        lock (Announcements)
        {
            if (!Announcements.Contains(Item) || !ValidWindow(Item.Id, Window)) return false;
            Persist(Item, null);
            ConsumeWindow(Window);
            Announcements.Remove(Item);
        }
        Record(Item.Id, "Announcement acknowledged");
        await CloseWindowAsync(Item, Window, Token);
        return true;
    }

    private async Task CloseWindowAsync(RepeatingAnnouncement Item, Guid? Window, CancellationToken Token)
    {
        if (TryGet(Item.Id, out var Connection) && Connection is OfficeOutput Office)
            await Office.SetWindowAsync(Window ?? Item.Playback, false, Token);
        if (Item.Playback != Guid.Empty && Sessions.GetValueOrDefault(Item.Id) == Item.Playback)
            await StopPlaybackAsync(Item.Id, Token, Item.Playback);
    }

    public async Task RepeatAnnouncementAsync(string Id, ITextToSpeechProvider Tts, CancellationToken Token)
    {
        if (IsBusy(Id) || !Connections.ContainsKey(Id)) return;
        RepeatingAnnouncement? Item;
        lock (Announcements)
        {
            var Now = Clock.GetUtcNow();
            Item = Announcements.Where(Alert => Alert.Id == Id && Alert.NextTicks <= Now.UtcTicks)
                .OrderBy(Alert => Alert.NextTicks).ThenByDescending(Alert => Alert.Importance).FirstOrDefault();
            if (Item == null) return;
            Item.NextTicks = long.MaxValue;
        }
        try
        {
            if (!await PlayAnnouncementAsync(Id, Item.Text, Tts, Token, false, Item.Importance, Item, Item.NotificationId, Item.Broadcast))
                lock (Announcements) if (Item.NextTicks == long.MaxValue) Item.NextTicks = Clock.GetUtcNow().AddMilliseconds(250).UtcTicks;
        }
        catch
        {
            lock (Announcements) if (Item.NextTicks == long.MaxValue) Item.NextTicks = Clock.GetUtcNow().AddSeconds(10).UtcTicks;
            throw;
        }
    }
    private sealed class SessionCancellation(CancellationTokenSource Source)
    {
        public CancellationTokenSource Source { get; } = Source;
        public volatile bool StopRequested;
    }
    private readonly ConcurrentDictionary<Guid, SessionCancellation> Cancellations = new();
    private readonly ConcurrentDictionary<string, SatelliteRuntimeState> Runtime = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<SatelliteHistoryEvent>> History = new();
    public int Count => Connections.Count;
    public string[] ConnectedIds => Connections.Keys.Order(StringComparer.Ordinal).ToArray();
    public int ActiveSessionCount => Sessions.Count;
    public bool Register(ISatelliteConnection Connection)
    {
        if (!Connections.TryAdd(Connection.SatelliteId, Connection)) { return false; }
        Update(Connection.SatelliteId, State => State with { ConnectionState = "Online", ConnectedAt = DateTimeOffset.UtcNow,
            VoiceOwnership = VoiceOwnership.Unknown, LastError = null, Activity = VoiceSessionState.Idle,
            CurrentVoiceSessionId = null, Capabilities = new(), VoiceConfiguration = new([], [], 0), CurrentPlaybackState = "Unknown" });
        Record(Connection.SatelliteId, "Connected");
        return true;
    }
    public void Disconnect(ISatelliteConnection Connection)
    {
        if (!((ICollection<KeyValuePair<string, ISatelliteConnection>>)Connections).Remove(new(Connection.SatelliteId, Connection))) { return; }
        Sessions.TryRemove(Connection.SatelliteId, out _);
        Update(Connection.SatelliteId, State => State with { ConnectionState = "Offline", VoiceOwnership = VoiceOwnership.Unknown,
            CurrentVoiceSessionId = null, Activity = VoiceSessionState.Disconnected, CurrentPlaybackState = "Unknown" }, false);
        Record(Connection.SatelliteId, "Disconnected");
    }
    public bool BeginSession(string Satellite, Guid Session, CancellationTokenSource? Cancellation = null)
    {
        if (Cancellation is not null) { Cancellations[Session] = new(Cancellation); }
        if (Sessions.TryAdd(Satellite, Session)) { return true; }
        Cancellations.TryRemove(Session, out _);
        return false;
    }
    public async Task<bool> StopAsync(string Id, CancellationToken Token)
    {
        RepeatingAnnouncement? Pending;
        lock (Announcements)
        {
            Pending = Announcements.LastOrDefault(Item => Item.Id == Id);
            if (Pending is { Broadcast: null })
            {
                Persist(Pending, null);
                Announcements.Remove(Pending);
            }
        }
        if (Pending is { Broadcast: null } && TryGet(Id, out var Output) && Output is OfficeOutput Office)
            await Office.SetWindowAsync(Pending.Playback, false, Token);
        if (Pending?.Broadcast is { } Broadcast)
        {
            var Playing = Pending.Playback != Guid.Empty && Sessions.GetValueOrDefault(Id) == Pending.Playback;
            await CancelBroadcastAsync(Broadcast, Token);
            if (Playing) return true;
        }
        return await StopPlaybackAsync(Id, Token);
    }

    private async Task<bool> StopPlaybackAsync(string Id, CancellationToken Token, Guid? Expected = null)
    {
        if (!TryGet(Id, out var Connection)) { return false; }
        if (Connection is IAcknowledgementListener Listener) await Listener.StopAcknowledgementListeningAsync(Token);
        var Session = Sessions.GetValueOrDefault(Id);
        if (Expected.HasValue && Expected != Session) return false;
        Cancellations.TryGetValue(Session, out var Cancellation);
        if (Cancellation is not null) { Cancellation.StopRequested = true; }
        Record(Id, "Stop requested", SessionId: Session == Guid.Empty ? null : Session);
        try { await Connection!.SendEventAsync(new("stop-playback"), Token); }
        finally
        {
            try { Cancellation?.Source.Cancel(); } catch (ObjectDisposedException) { }
        }
        return true;
    }
    public bool IsBusy(string Satellite) => Sessions.ContainsKey(Satellite)
        || Connections.GetValueOrDefault(Satellite) is OfficeOutput { Busy: true };
    public bool IsStopRequested(Guid Session) => Cancellations.TryGetValue(Session, out var Cancellation) && Cancellation.StopRequested;
    public void EndSession(string Satellite, Guid Session)
    {
        Cancellations.TryRemove(Session, out _);
        if (((ICollection<KeyValuePair<string, Guid>>)Sessions).Remove(new(Satellite, Session)))
            Update(Satellite, State => State with { CurrentVoiceSessionId = null }, false);
    }
    public bool TryGet(string Satellite, out ISatelliteConnection? Connection) => Connections.TryGetValue(Satellite, out Connection);
    public SatelliteRuntimeState State(string Id) => Runtime.GetValueOrDefault(Id) ?? new();
    public void Update(string Id, Func<SatelliteRuntimeState, SatelliteRuntimeState> Change, bool Seen = true)
    {
        Runtime.AddOrUpdate(Id, _ => Apply(new()), (_, State) => Apply(State));
        SatelliteRuntimeState Apply(SatelliteRuntimeState State) => Seen ? Change(State) with { LastSeen = DateTimeOffset.UtcNow } : Change(State);
    }
    public void Record(string Id, string Type, string? Detail = null, Guid? SessionId = null, Guid? TraceId = null)
    {
        var Events = History.GetOrAdd(Id, _ => new());
        Events.Enqueue(new(DateTimeOffset.UtcNow, Sanitizer.Text(Type, 128), Detail is null ? null : Sanitizer.Text(Detail, 512),
            SessionId, TraceId ?? (RunTracing.RunId == Guid.Empty ? null : RunTracing.RunId)));
        while (Events.Count > 100) { Events.TryDequeue(out _); }
    }
    public SatelliteHistoryEvent[] Events(string Id) => History.TryGetValue(Id, out var Events) ? Events.ToArray() : [];
    public void Stage(string Id, Guid Session, VoiceSessionState Stage, Guid? Conversation = null)
    {
        if (!Sessions.TryGetValue(Id, out var Current) || Current != Session) { return; }
        Update(Id, State => State with { CurrentVoiceSessionId = Session, Activity = Stage, ConversationId = Conversation ?? State.ConversationId });
        Record(Id, Stage.ToString(), SessionId: Session);
    }
    public Task<bool> AnnounceAsync(string Id, string Text, ITextToSpeechProvider Tts, CancellationToken Token, bool RequireVolume = false,
        AnnouncementImportance Importance = AnnouncementImportance.Notify, Guid? NotificationId = null, AnnouncementBroadcast? Broadcast = null,
        AlertTarget? Target = null)
        => PlayAnnouncementAsync(Id, Text, Tts, Token, RequireVolume, Importance, null, NotificationId, Broadcast, Target);

    private async Task<bool> PlayAnnouncementAsync(string Id, string Text, ITextToSpeechProvider Tts, CancellationToken Token,
        bool RequireVolume, AnnouncementImportance Importance, RepeatingAnnouncement? Repeat, Guid? NotificationId, AnnouncementBroadcast? Broadcast, AlertTarget? Target = null)
    {
        if (Broadcast is not null) lock (Broadcast.Gate) { if (Broadcast.Acknowledged) return true; }
        if (!Enum.IsDefined(Importance)) throw new ArgumentOutOfRangeException(nameof(Importance));
        if (!State(Id).Capabilities.AnnouncementPlayback || !TryGet(Id, out var Connection)) { return false; }
        if (Connection is OfficeOutput { Busy: true }) return false;
        // Office uses its configured speech gain for every alert, without changing device volume.
        if (RequireVolume && Connection is not OfficeOutput && (!State(Id).Capabilities.VolumeControl || State(Id).CurrentVolume is null)) { return false; }
        // A repeat may become due while the controller is closing the last mic turn.
        // Confirm the listening window has released the device before sending playback.
        if (Connection is IAcknowledgementListener ActiveListener) await ActiveListener.StopAcknowledgementListeningAsync(Token);
        var Session = Guid.NewGuid();
        using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (!BeginSession(Id, Session, Timeout)) { return false; }
        if (NotificationId is { } NoticeId) NotificationSessions[Session] = NoticeId;
        RepeatingAnnouncement? Pending = null;
        if (Importance is AnnouncementImportance.Acknowledge or AnnouncementImportance.Alarm)
        {
            lock (Broadcast?.Gate ?? Announcements)
            lock (Announcements)
            {
                if (Broadcast?.Acknowledged == true || Repeat != null &&
                    (Repeat.NextTicks != long.MaxValue || !Announcements.Remove(Repeat)))
                {
                    NotificationSessions.TryRemove(Session, out _);
                    EndSession(Id, Session);
                    return true;
                }
                Pending = Repeat ?? new(Id, Text, Target, Importance, NotificationId, Broadcast);
                Pending.Playback = Session;
                foreach (var Other in Announcements.Where(Item => Item.Id == Id)) Other.ListenUntilTicks = 0;
                // Local dismissal follows the most recently heard occurrence, including repeats.
                Announcements.Add(Pending);
            }
        }
        var PreviousVolume = State(Id).Capabilities.VolumeControl ? State(Id).CurrentVolume : null;
        try
        {
            Timeout.CancelAfter(TimeSpan.FromSeconds(60));
            if (PreviousVolume is not null)
                await Connection!.SendEventAsync(new("set-volume", "0.9"), Timeout.Token);
            await Connection!.SendEventAsync(new("announcement", Text, Session), Timeout.Token);
            await Connection.SendAudioAsync(AnnouncementAudio(Text, Tts, Importance, Timeout.Token), Timeout.Token);
            if (Pending is not null)
            {
                var Now = Clock.GetUtcNow();
                lock (Announcements)
                {
                    // An acknowledgement or snooze may race the physical playback receipt.
                    if (Announcements.Contains(Pending) && Pending.NextTicks == long.MaxValue)
                    {
                        var Next = Now.Add(Importance == AnnouncementImportance.Alarm
                            ? AnnouncementLevels.AlarmRepeatInterval : AnnouncementLevels.AcknowledgeRepeatInterval).UtcTicks;
                        if (Persist(Pending, Next))
                        {
                            Pending.NextTicks = Next;
                            Pending.ListenUntilTicks = Now.AddSeconds(10).UtcTicks;
                        }
                    }
                }
            }
            Record(Id, "Announcement completed", SessionId: Session);
            return true;
        }
        catch (Exception Error) when (Error is OperationCanceledException or IOException && !Token.IsCancellationRequested
            && Cancellations.TryGetValue(Session, out var Cancellation) && Cancellation.StopRequested)
        {
            // Explicit dismissal consumes the notification; timers must not immediately replay it.
            Record(Id, "Announcement cancelled", SessionId: Session);
            return true;
        }
        catch (Exception)
        {
            // The scheduler still owns a failed first delivery. Preserve independent repeats.
            if (Pending != null && Repeat == null)
                lock (Announcements) if (!Pending.Persisted) Announcements.Remove(Pending);
            Record(Id, "Announcement failed", SessionId: Session);
            throw;
        }
        finally
        {
            try
            {
                if (PreviousVolume is not null)
                {
                    using var Restore = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    await Connection!.SendEventAsync(new("set-volume", PreviousVolume.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)), Restore.Token);
                }
            }
            finally
            {
                NotificationSessions.TryRemove(Session, out _);
                try
                {
                    if (Connection is OfficeOutput { SupportsAcknowledgementListening: true } Office &&
                        Pending != null && ShouldListen(Pending))
                        await Office.SetWindowAsync(Session, true, Token);
                }
                finally { EndSession(Id, Session); }
                if (Pending is not null && ShouldListen(Pending) && Connection is not OfficeOutput { SupportsAcknowledgementListening: true })
                {
                    if (Connection is IAcknowledgementListener { SupportsAcknowledgementListening: true } Listener)
                        await Listener.ListenForAcknowledgementAsync(TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref Pending.ListenUntilTicks) - Clock.GetUtcNow().UtcTicks)), Token);
                    else Record(Id, "Acknowledgement microphone unavailable", "Wake word acknowledgement remains available.");
                }
            }
        }
    }

    private async IAsyncEnumerable<AudioChunk> AnnouncementAudio(string Text, ITextToSpeechProvider Tts, AnnouncementImportance Importance,
        [EnumeratorCancellation] CancellationToken Token)
    {
        AudioChunk? Format = null;
        var Count = Importance == AnnouncementImportance.HighImportance ? 2 : 1;
        for (var Repetition = 0; Repetition < Count; Repetition++)
        {
            Format = null;
            await foreach (var Chunk in Tts.SynthesizeAsync(Text, new(), Token).WithCancellation(Token))
            {
                if (Format is null)
                {
                    Format = Chunk;
                    if (Tone("awake", Chunk) is { } Hello) yield return Hello;
                    if (Importance is AnnouncementImportance.HighImportance or AnnouncementImportance.Alarm)
                        for (var Beep = 0; Beep < 2; Beep++)
                            if (Tone("awake", Chunk) is { } Extra) yield return Extra;
                }
                yield return Chunk;
            }
        }
        if (Format is not null && Tone("goodbye", Format) is { } Goodbye) yield return Goodbye;

        AudioChunk? Tone(string Name, AudioChunk Output)
        {
            // Tone previews already contain their requested cue.
            if (Tones is not { Enabled: true } || Tts is TonePreviewSpeech) return null;
            return Tones.RenderFor(Name, Output);
        }
    }
}
