using System.Text;
using System.Text.RegularExpressions;

namespace Assister.Voice;

// Keep punctuation until the next character arrives, so decimal points and split deltas stay intact.
public sealed class SentenceBuffer(bool EarlyPhrases = false)
{
    private readonly StringBuilder Pending = new();
    public IReadOnlyList<string> Append(string Delta, bool Final = false)
    {
        Pending.Append(Delta);
        var Sentences = new List<string>();
        while (Pending.Length > 0)
        {
            var End = -1;
            for (var Index = 0; Index + 1 < Pending.Length; Index++)
            {
                if (!char.IsWhiteSpace(Pending[Index + 1])) continue;
                if (EarlyPhrases && Pending[Index] == '.' &&
                    Regex.IsMatch(Pending.ToString(0, Index + 1), @"\b(?:[A-Z]|[Mm]rs?|[Dd]r|[Pp]rof|[Mm]s|[Ss]t|[Jj]r|[Ss]r|[Ee]\.g|[Ii]\.e|[aApP]\.[mM])\.$"))
                    continue;
                if (Pending[Index] is '.' or '!' or '?')
                { End = Index + 1; break; }
                if (EarlyPhrases && Index >= 26 && Pending[Index] is ',' or ';' or '—')
                {
                    var Clause = Pending.ToString(0, Index);
                    if (Clause.Count(char.IsWhiteSpace) >= 4 &&
                        !Regex.IsMatch(Clause, @"(?i)\b(?:not|never|unless|except|neither|without|no|if|only|until|cannot|but)\b|n['’]t\b|\d$"))
                    { End = Index + 1; break; }
                }
            }
            var Bound = EarlyPhrases ? 220 : 512;
            if (End < 0 && Pending.Length >= Bound)
            {
                End = Bound;
                for (var Index = Bound - 1; Index >= Bound / 2; Index--)
                    if (char.IsWhiteSpace(Pending[Index])) { End = Index; break; }
                if (char.IsHighSurrogate(Pending[End - 1])) End--;
            }
            if (End < 0 && Final) { End = Pending.Length; }
            if (End < 0) { break; }
            var Sentence = Pending.ToString(0, End).Trim();
            Pending.Remove(0, End);
            if (Sentence.Length > 0) { Sentences.Add(Sentence); }
        }
        return Sentences;
    }
}
