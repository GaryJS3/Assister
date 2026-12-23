using System.Globalization;
using System.Text.RegularExpressions;

// Join the PC's level-only traces to the controller's journal by grant.
// Session closure is a protocol event. Only the USB trace estimates quiet.
internal static class OfficeStopReport
{
    private const int Threshold = -42;

    public static IEnumerable<string> Measure(int OffsetMs, IEnumerable<string> Journal, IEnumerable<string> Logs)
    {
        var Decisions = Journal.Select(Line => Regex.Match(Line,
                @"^(\d+\.\d+) .*Live session=(\d+) intent=Stop "))
            .Where(M => M.Success)
            .ToLookup(M => M.Groups[2].Value, M => decimal.Parse(M.Groups[1].Value, CultureInfo.InvariantCulture) * 1000);

        foreach (var Log in Logs)
        foreach (var Trial in Regex.Split(Log, @"(?m)(?=^\d+ .+ attempt \d+\r?$)"))
        {
            if (!Regex.IsMatch(Trial, @"^\d+ Stop\.? attempt \d+\r?\n", RegexOptions.IgnoreCase)) continue;
            string Field(string Pattern) => Regex.Match(Trial, Pattern).Groups[1].Value;
            var Sessions = Regex.Matches(Trial, @"Live session (\d+) granted")
                .Select(M => M.Groups[1].Value).Distinct().ToArray();
            var Session = Sessions.Length == 1 ? Sessions[0] : "";
            var Room = Field(@"Room RMS=(-?\d+(?:[.,]\d+)?) ").Replace(',', '.');
            bool? Loud = decimal.TryParse(Room, CultureInfo.InvariantCulture, out var Level) ? Level > Threshold : null;
            var Ring = Field(@"Office queue reply=\d+ state=cancelled .*ringFrames=(\d+)");
            var Stop = Field($@"Live session={Session} intent=Stop elapsedMs=(\d+)");
            var Close = Field($@"Live session {Session} closed after (\d+) ms");
            int? ToClose = int.TryParse(Stop, out var At) && int.TryParse(Close, out var End) ? End - At : null;
            int? ToDecision = null, ToQuiet = null;
            string Outcome;
            if (Sessions.Length > 1) Outcome = "ambiguous-grant";
            else if (Session == "") Outcome = "no-grant";
            else if (Stop == "") Outcome = "no-stop";
            else if (Decisions[Session].Count() != 1) Outcome = "missing-or-ambiguous-time";
            else if (!long.TryParse(Field(@"PC origin (\d+) ms UTC"), out var Origin)) Outcome = "no-origin";
            else
            {
                var Decision = decimal.Round(Decisions[Session].Single() - OffsetMs - Origin);
                var HasPrompt = int.TryParse(Field(@"Speaking [Ss]top\.? at (\d+) ms"), out var Prompt);
                if (Decision is < 0 or > 30000 || HasPrompt && Decision < Prompt) Outcome = "clock-mismatch";
                else
                {
                    if (HasPrompt) ToDecision = (int)Decision - Prompt;
                    ToQuiet = QuietStart(Field(@"Mic ms:RMS dBFS ([^\r\n]+)"), (int)Decision) - (int)Decision;
                    Outcome = ToQuiet == null ? "no-quiet-evidence" : ToQuiet <= 250 ? "within-250ms" : "over-250ms";
                }
            }
            yield return $"{Session},{Outcome},{Ring},{Room},{Loud},{ToDecision},{ToClose},{ToQuiet}";
        }
    }

    // Each reading represents 50 ms. Never bridge missing or reordered bins.
    private static int? QuietStart(string Levels, int Decision)
    {
        int Run = 0, First = 0;
        int? Previous = null;
        bool Audible = false;
        foreach (Match Bin in Regex.Matches(Levels, @"(-?\d+):(-?\d+)"))
        {
            var Ms = int.Parse(Bin.Groups[1].Value);
            if (Ms < Decision - 300) continue;
            if (Previous == null && Ms > Decision) return null;
            if (Ms - Previous is <= 0 or >= 100) return null;
            Previous = Ms;
            if (int.Parse(Bin.Groups[2].Value) > Threshold)
            {
                Audible = true;
                Run = 0;
                continue;
            }
            if (Ms < Decision) continue;
            if (!Audible) return null;
            if (Run++ == 0) First = Ms;
            if (Run == 6) return First;
        }
        return null;
    }
}
