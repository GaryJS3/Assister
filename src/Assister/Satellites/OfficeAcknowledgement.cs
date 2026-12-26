using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Assister.Voice;

namespace Assister.Satellites;

internal sealed partial class ConfirmedWakeLink
{
    private uint FinishedAlert;
    private AlertWindow? Acknowledgement;

    private sealed class AlertWindow
    {
        public readonly uint Session = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        public readonly CancellationTokenSource Cancel = new();
        public readonly Channel<byte[][]> Speech = Channel.CreateBounded<byte[][]>(3);
        public LiveSpeechDetector? Detector;
        private readonly List<byte[]> Lead = [];
        public double Floor = double.MaxValue;
        public int Sequence;
        public double Peak;

        public void Clear()
        {
            Detector?.Clear();
            foreach (var Block in Lead) Array.Clear(Block);
        }

        public void Append(ReadOnlySpan<byte> Frame)
        {
            if (Cancel.IsCancellationRequested) return;
            if (BinaryPrimitives.ReadUInt16BigEndian(Frame[5..]) != Sequence++ || Sequence > 125)
            {
                Cancel.Cancel();
                return;
            }
            var Level = Rms(Frame[7..]);
            Peak = Math.Max(Peak, Level);
            var Audio = Frame[7..].ToArray();
            if (Detector == null)
            {
                Floor = Math.Min(Floor, Level);
                Lead.Add(Audio);
                if (Lead.Count < 5) return;
                // Short replies need enough silence to separate them from room noise
                // without using the full conversational pause at the end of the window.
                Floor = Math.Clamp(Floor * 2.5, 180, 1800);
                Detector = new(Floor, null, EndQuietFrames: 7);
                foreach (var Block in Lead) Detector.Append(Block, false, false, false);
                Lead.Clear();
                return;
            }
            var Phrase = Detector.Append(Audio, false, false, false);
            if (Phrase != null && !Speech.Writer.TryWrite(Phrase))
                foreach (var Part in Phrase) Array.Clear(Part);
        }
    }

    private async Task ListenForAlertAsync(Guid Playback, ChannelWriter<byte[]> Reports, CancellationToken Token)
    {
        var Window = new AlertWindow();
        using var Cancel = Window.Cancel;
        uint Reply;
        lock (Sync)
        {
            if (!AlertReady || Current != null || Player != null || Attached == null || FinishedAlert == 0) return;
            Reply = FinishedAlert;
            FinishedAlert = 0;
            Acknowledgement = Window;
        }
        var Lights = new OfficeRing(Send, Log);
        using var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token, Cancel.Token);
        var Duration = TimeSpan.FromSeconds(10);
        Limit.CancelAfter(Duration);
        try
        {
            await Send(new { type = "alert_listen", session = Window.Session, reply = Reply });
            Lights.Show(OfficeLight.FollowUp, Duration);
            Log.LogInformation("Office alert listening reply={Reply}", Reply);
            await foreach (var Frames in Window.Speech.Reader.ReadAllAsync(Limit.Token))
            {
                var Pcm = new byte[Frames.Length * FrameBytes];
                for (var I = 0; I < Frames.Length; I++)
                {
                    Frames[I].CopyTo(Pcm, I * FrameBytes);
                    Array.Clear(Frames[I]);
                }
                try
                {
                    var Result = await Asr.TranscribeAsync(Sample(Pcm), new("en"), Limit.Token);
                    var Text = LiveSessionRules.WithoutWake(Result.Text);
                    Log.LogInformation("Office alert speech frames={Frames} words={Count}", Frames.Length, Text.Split(" ", StringSplitOptions.RemoveEmptyEntries).Length);
                    if (Encoding.UTF8.GetByteCount(Text) > 2000 ||
                        !AnnouncementLevels.IsAcknowledgement(Text) && !SnoozeCommand.TryParse(Text, out _, out _)) continue;
                    var Response = new byte[16 + Encoding.UTF8.GetByteCount(Text)];
                    Playback.TryWriteBytes(Response);
                    Encoding.UTF8.GetBytes(Text, Response.AsSpan(16));
                    await Reports.WriteAsync(Response, Limit.Token);
                    Log.LogInformation("Office alert acknowledgement candidate reply={Reply}", Reply);
                    // Only the controller knows whether a name uniquely matched.
                    // Its close message ends this window on success.
                }
                finally { Array.Clear(Pcm); }
            }
        }
        catch (OperationCanceledException) when (Limit.IsCancellationRequested) { }
        catch (Exception Error) { Log.LogWarning("Office alert listening failed ({Kind})", Error.GetType().Name); }
        finally
        {
            Lights.Close();
            lock (Sync)
            {
                Retired = Window.Session;
                Acknowledgement = null;
                Window.Clear();
                while (Window.Speech.Reader.TryRead(out var Frames))
                    foreach (var Part in Frames) Array.Clear(Part);
            }
            await Send(new { type = "listen_close", session = Window.Session });
            Log.LogInformation("Office alert listening closed reply={Reply} frames={Frames} peak={Peak:F0} threshold={Floor:F0}", Reply, Window.Sequence, Window.Peak, Window.Floor);
        }
    }
}
