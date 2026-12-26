using System.Net.WebSockets;
using System.Threading.Channels;

namespace Assister.Satellites;

internal sealed partial class ConfirmedWakeLink
{
    private async Task ConnectOutputAsync(string Key, CancellationToken Token)
    {
        while (!Token.IsCancellationRequested)
        {
            try
            {
                using var Socket = new ClientWebSocket();
                Socket.Options.SetRequestHeader("X-Office-Token", Key);
                Socket.Options.SetRequestHeader("X-Native-Device", Device);
                if (ListenAfterAlert) Socket.Options.SetRequestHeader("X-Office-Listen", OfficeOutput.ListenFeature);
                Socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
                await Socket.ConnectAsync(new($"ws://127.0.0.1:{ControllerPort}{OfficeOutput.Path}"), Token);
                await ReceiveAlertsAsync(Socket, Token);
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested) { return; }
            catch (Exception Error) { Log.LogWarning("Office output disconnected ({Kind})", Error.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task ReceiveAlertsAsync(WebSocket Socket, CancellationToken Token)
    {
        using var Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var Reports = Channel.CreateBounded<byte[]>(16);
        lock (Sync)
        {
            Status = Reports.Writer;
            ReportAvailability();
        }
        var Sender = SendReportsAsync();
        try { await ReadAlertsAsync(Socket, Reports.Writer, Lifetime.Token); }
        finally
        {
            lock (Sync) Status = null;
            Reports.Writer.TryComplete();
            Lifetime.Cancel();
            await Sender;
        }

        async Task SendReportsAsync()
        {
            try
            {
                await foreach (var Value in Reports.Reader.ReadAllAsync(Lifetime.Token))
                    await Socket.SendAsync(Value.AsMemory(), WebSocketMessageType.Binary, true, Lifetime.Token);
            }
            catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
            finally { Lifetime.Cancel(); }
        }
    }

    private ChannelWriter<byte[]>? Status;

    private void ReportAvailability()
    {
        if (Status?.TryWrite([AlertReady && Current == null ? OfficeOutput.Available : OfficeOutput.Unavailable]) == false)
            Status.TryComplete();
    }

    private async Task ReadAlertsAsync(WebSocket Socket, ChannelWriter<byte[]> Reports, CancellationToken Token)
    {
        var Buffer = new byte[8192];
        var Read = Socket.ReceiveAsync(Buffer.AsMemory(), Token).AsTask();
        while (true)
        {
            var First = await Read;
            if (ListenAfterAlert && First.MessageType == WebSocketMessageType.Text && First.EndOfMessage)
            {
                if (!Guid.TryParseExact(System.Text.Encoding.ASCII.GetString(Buffer, 0, First.Count), "N", out var Session)) return;
                Read = Socket.ReceiveAsync(Buffer.AsMemory(), Token).AsTask();
                if (Session == Guid.Empty) continue;
                using var Stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
                var Listening = ListenForAlertAsync(Session, Reports, Stop.Token);
                if (await Task.WhenAny(Listening, Read) == Read) Stop.Cancel();
                await Listening;
                continue;
            }
            using var Audio = new MemoryStream();
            while (true)
            {
                var Part = await Read;
                if (Part.MessageType != WebSocketMessageType.Binary || Audio.Length + Part.Count > OfficeOutput.MaxBytes) return;
                Audio.Write(Buffer, 0, Part.Count);
                Read = Socket.ReceiveAsync(Buffer.AsMemory(), Token).AsTask();
                if (Part.EndOfMessage) break;
            }
            if (Audio.Length == 0 || Audio.Length % 2 != 0) return;
            using var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Limit.CancelAfter(TimeSpan.FromSeconds(60));
            var Playing = PlayAlertAsync(Audio.GetBuffer().AsMemory(0, (int)Audio.Length), Limit.Token);
            // The controller closes the connection to dismiss in-flight audio.
            if (await Task.WhenAny(Playing, Read) == Read) Limit.Cancel();
            var Delivered = await Playing;
            await Reports.WriteAsync([Delivered ? (byte)1 : (byte)0], Token);
        }
    }

    private bool AlertReady;
    private CancellationTokenSource? AlertCancellation;

    public void SetAlertReady(bool Ready)
    {
        lock (Sync)
        {
            if (AlertReady == Ready) return;
            AlertReady = Ready;
            ReportAvailability();
            if (!Ready)
            {
                AlertCancellation?.Cancel();
                Acknowledgement?.Cancel.Cancel();
                FinishedAlert = 0;
            }
        }
    }

    private async Task<bool> PlayAlertAsync(ReadOnlyMemory<byte> Audio, CancellationToken Token)
    {
        OfficePlayback Output;
        LiveReply Key;
        using var Lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Token = Lifetime.Token;
        lock (Sync)
        {
            if (!AlertReady || Attached == null || Current != null || Player != null || Owner.IsCancellationRequested) return false;
            FinishedAlert = 0;
            AlertCancellation = Lifetime;
            Key = new(uint.MaxValue, ++NextReply);
            Player = Output = new(Attached, Send, () => TimeSpan.FromSeconds(60), AbortLink, VoiceDivisor, Log,
                Ring ? new OfficeRing(Send, Log) : null, Alert: true);
        }
        try
        {
            await Output.StartAsync(Key, Token);
            await Output.WriteAsync(Key, new(Audio, 48000, 2, 1), Token);
            var Receipt = await Output.FinishAsync(Key, Token);
            var Complete = !Receipt.Cancelled && Receipt.PlayedSamples == Audio.Length / 2;
            lock (Sync) FinishedAlert = Complete ? Key.Id : 0;
            return Complete;
        }
        catch
        {
            try { await Output.CancelAsync(Key, CancellationToken.None); }
            catch { AbortLink(); }
            throw;
        }
        finally
        {
            Output.StopRing();
            lock (Sync) { Player = null; AlertCancellation = null; }
        }
    }
}
