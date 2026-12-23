using System.Text.RegularExpressions;
using Assister.Satellites;

namespace Assister.Voice;

public enum LiveIntent { Ignore, Silence, Cancel, Stop, Correct, Request, Resume }
public enum Exchange { Command, Question, Clarification, Conversation }
public enum ListeningPhase { Ordinary, Finishing, Prompt, Confirmation, Closed }

// Driven by monotonic elapsed time since activation. The endpoint loop is the
// sole writer. No user words are interpreted as action permissions here.
public sealed class LiveSessionRules
{
    public const string Renewal = "Would you like to continue?";
    private readonly TimeSpan Limit;
    private TimeSpan? Idle;
    private LiveReply? Active;
    private Exchange Last = Exchange.Question;
    public ListeningPhase Phase { get; private set; } = ListeningPhase.Ordinary;
    public TimeSpan Deadline { get; private set; }
    public TimeSpan Until => Idle is { } End && End < Deadline ? End : Deadline;
    public uint Session { get; private set; }

    public LiveSessionRules(uint Session, TimeSpan Limit, TimeSpan? InitialIdle = null)
    {
        if (Session == 0 || Limit <= TimeSpan.Zero || Limit > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(Limit));
        this.Session = Session;
        this.Limit = Deadline = Limit;
        Idle = InitialIdle;
    }

    public static string Normalize(string Text) =>
        Regex.Replace(Text.ToLowerInvariant().Replace("’", "").Replace("'", ""), @"[^\p{L}\p{N}]+", " ").Trim();

    public static LiveIntent Classify(string Text) => Normalize(Text) switch
    {
        "" or "cough" or "coughing" or "typing" or "silence" => LiveIntent.Ignore,
        var Words when IsAcknowledgment(Words) => LiveIntent.Ignore,
        "stop talking" or "stop speaking" or "please stop talking" or "stop talking please" => LiveIntent.Silence,
        "cancel" or "cancel that" or "never mind" or "nevermind" or "please cancel that" => LiveIntent.Cancel,
        "stop" or "stop stop" or "please stop" or "stop please" => LiveIntent.Stop,
        "continue" or "keep going" or "where were we" or "resume" => LiveIntent.Resume,
        var Words when Words.StartsWith("actually ", StringComparison.Ordinal) || Words.EndsWith(" instead", StringComparison.Ordinal) => LiveIntent.Correct,
        _ => LiveIntent.Request
    };

    internal static bool IsAcknowledgment(string Normalized) =>
        Regex.IsMatch(Normalized, @"^(?:(?:m+|h+m+|(?:e|u)?m+ ?h+ ?u?m+|uh huh|yeah|okay|ok|right)(?: |$))+$", RegexOptions.NonBacktracking);

    internal static bool CanReleaseHum(string Normalized)
    {
        // Tiny.en can decode a sustained "mm-hmm" as several unrelated
        // words. Exclude single-word command fragments and supported topics.
        var Words = Normalized.Split(' ');
        return Words.Length is 2 or 3 && PilotIntent(Normalized, true) == LiveIntent.Ignore &&
            PilotTopic(Normalized) == null &&
            !Words.Any(W => W is "stop" or "cancel" or "actually" or "instead" or "turn" or "never" or "continue" or "resume");
    }

    public static TimeSpan FollowUp(Exchange Kind) => TimeSpan.FromSeconds(Kind switch
    {
        Exchange.Command => 3, Exchange.Conversation => 30, _ => 15
    });

    // Preserve the original numbers, punctuation and case for Assister. The
    // wake word can still be present in the pre-roll or on a follow-up.
    public static string WithoutWake(string Text) =>
        Regex.Replace(Text.Trim(), @"^(?:(?:hey|okay|ok)[\s,!.]+)?jarvis\b[\s,!.?:-]*", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static (LiveIntent Intent, string Message) AssistantIntent(string Text, bool Overlapping)
    {
        var Message = WithoutWake(Text);
        var Addressed = Message != Text.Trim();
        var Words = Normalize(Message);
        if (Words is "" or "hey" or "you" or "thanks for watching" or "thank you for watching" or "music" or
            "applause" or "background noise" or "inaudible" or "blank audio" or "unrecognized" ||
            Message.Length > 1000 || Message.StartsWith('[') && Message.EndsWith(']'))
            return (LiveIntent.Ignore, "");
        // STT sometimes folds a farewell or an explicit retraction into the
        // same transcript as a request. Do not dispatch the abandoned action.
        if (Regex.IsMatch(Words, @"^(?:no thank you|thanks|thank you|goodbye)(?: jarvis)?(?: i appreciate it(?: though)?)?$" +
                @"|(?:^| )(?:never mind|nevermind) jarvis(?: |$)| (?:never mind|nevermind)$|^(?:stop|cancel|cancel that) jarvis$",
                RegexOptions.NonBacktracking) || WakeFeedback.Classify(Message) == "false_positive" ||
            Words is "thats all" or "bye")
            return (LiveIntent.Stop, "");
        var Intent = Classify(Message);
        if (Intent is LiveIntent.Request or LiveIntent.Correct)
        {
            if (StopCommands.IsStop(Message)) return (LiveIntent.Stop, "");
            // A fragment of the assistant's own speech must not become a
            // fresh tool request. Local playback controls remain available.
            if (Overlapping && !Addressed) return (LiveIntent.Ignore, "");
        }
        return (Intent, Message);
    }

    public static LiveIntent PilotIntent(string Text, bool DuringOutput = false)
    {
        var Intent = Classify(Text);
        if (Intent is not (LiveIntent.Request or LiveIntent.Correct)) return Intent;
        var Topic = PilotTopic(Text);
        if (Topic == null) return LiveIntent.Ignore;
        // While speech is playing, the recognizer can blend a backchannel
        // with reply fragments. Require a clock question or explicit request.
        if (DuringOutput && Topic == "time" && !Regex.IsMatch(Normalize(Text),
            @"\b(?:what time is it|what(?:s| is) the (?:current )?time|tell me (?:the )?time|do you (?:have|know) the time|time please)\b"))
            return LiveIntent.Ignore;
        return Intent;
    }

    public static bool MayRetryStop(string Text, bool Paused = false)
    {
        if (Classify(Text) != LiveIntent.Request) return false;
        var Words = Normalize(Text);
        if (PilotStopTargets.Resolve(Words) != null) return false;
        if (Paused)
        {
            // A clipped first word or a final "time" can hide a named
            // command. Ask the independent recognizer about the whole phrase.
            if (PilotIntent(Words, true) != LiveIntent.Ignore) return false;
            var Parts = Words.Split(' ');
            return Parts.Length is >= 2 and <= 8 &&
                !Parts.Any(W => W is "dont" or "not" or "never" or "no" or "start" or "set" or "turn" or "cancel");
        }
        if (PilotTopic(Text) != null) return false;
        return !Words.Contains(' ') || Words.StartsWith("stop the ", StringComparison.Ordinal);
    }

    // The second recognition pass can only resolve a stop of the same
    // scope. Never turn a named command into a global stop or vice versa.
    public static string ResolveStop(string Text, string Retry, bool Paused = false)
    {
        if (!MayRetryStop(Text, Paused)) return Text;
        var Words = Normalize(Retry);
        if (!Paused && !Normalize(Text).Contains(' ')) return Words == "stop" ? Words : Text;
        var Target = PilotStopTargets.Resolve(Words);
        return Target != null && PilotStopTargets.Agrees(Text, Target) ? Words : Text;
    }

    // Restrict the diagnostic vocabulary before cutting off another answer.
    // Unknown ASR output cannot start the simulator or renew idle time.
    public static string? PilotTopic(string Text)
    {
        var Normal = Normalize(Text);
        var Words = Normal.Split(' ');
        if (PilotStopTargets.Resolve(Normal) != null) return "named-stop";
        if (Words.Contains("tomorrow")) return "tomorrow";
        if (Words.Contains("forecast") || Words.Contains("weather")) return "forecast";
        if (Words.Contains("calendar") || Words.Contains("meetings")) return "calendar";
        if (Words.Contains("time")) return "time";
        if (Normal.StartsWith("turn on ", StringComparison.Ordinal) && Words.Contains("lights")
            || Words.Contains("actually") && Words.Contains("instead")) return "lights";
        if (Normal.StartsWith("stop ", StringComparison.Ordinal) && Words.Any(W => W is "timer" or "fan" or "alert"))
            return "named-stop";
        return null;
    }

    public void Start(LiveReply Reply, Exchange Kind)
    {
        if (Active != null || Reply.Session != Session || Phase is not (ListeningPhase.Ordinary or ListeningPhase.Prompt))
            throw new InvalidOperationException("Invalid reply lifetime.");
        Active = Reply;
        Idle = null;
        if (Phase == ListeningPhase.Ordinary) Last = Kind;
    }

    public ListeningPhase Tick(TimeSpan Now)
    {
        if (Phase is ListeningPhase.Ordinary or ListeningPhase.Confirmation && Now >= Until)
            Phase = Active != null && Phase == ListeningPhase.Ordinary && Now >= Deadline
                ? ListeningPhase.Finishing : ListeningPhase.Closed;
        return Phase;
    }

    public void AwaitFreshRequest(TimeSpan Now)
    {
        if (Phase == ListeningPhase.Ordinary && Active is null) Idle = Now + TimeSpan.FromSeconds(18);
    }

    public bool Complete(PlaybackReceipt Receipt, TimeSpan Now, uint ConfirmationSession = 0, TimeSpan? Window = null)
    {
        if (Receipt.Reply != Active) return false;
        Tick(Now);
        Active = null;
        if (Receipt.Cancelled)
        {
            if (Phase != ListeningPhase.Ordinary) Close();
            return false;
        }
        if (Phase == ListeningPhase.Finishing) Phase = ListeningPhase.Prompt;
        else if (Phase == ListeningPhase.Prompt)
        {
            if (ConfirmationSession == 0 || ConfirmationSession == Session) { Close(); return false; }
            Phase = ListeningPhase.Confirmation;
            Session = ConfirmationSession;
            Deadline = Now + TimeSpan.FromSeconds(5);
        }
        else if (Phase == ListeningPhase.Ordinary) Idle = Now + (Window ?? FollowUp(Last));
        return true;
    }

    public bool Confirm(uint Grant, uint Fresh, string Text, TimeSpan Now, TimeSpan? Window = null)
    {
        if (Tick(Now) != ListeningPhase.Confirmation || Grant != Session) return false;
        if (Fresh == 0 || Fresh == Grant || Normalize(Text) is not ("yes" or "continue" or "keep going" or "please" or "yes please"))
        {
            Close();
            return false;
        }
        Session = Fresh;
        Deadline = Now + Limit;
        Idle = Now + (Window ?? FollowUp(Last));
        Phase = ListeningPhase.Ordinary;
        return true;
    }

    public void Close()
    {
        Phase = ListeningPhase.Closed;
        Active = null;
    }

    public void Silent(TimeSpan Now)
    {
        if (Phase == ListeningPhase.Ordinary && Active == null)
            Idle ??= Now + FollowUp(Exchange.Command);
    }
}
