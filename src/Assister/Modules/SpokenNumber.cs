using System.Globalization;

namespace Assister.Modules;

internal static class SpokenNumber
{
    public const string Pattern = @"(?:[0-9]{1,6}|a|an|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|fifteen|twenty|thirty|sixty)";
    public const string Duration = @"(?<amount>" + Pattern + @")[ -](?<unit>seconds?|minutes?|hours?)";

    public static int Parse(string Text) => Text.ToLowerInvariant() switch
    {
        "a" or "an" or "one" => 1, "two" => 2, "three" => 3, "four" => 4, "five" => 5, "six" => 6,
        "seven" => 7, "eight" => 8, "nine" => 9, "ten" => 10, "eleven" => 11, "twelve" => 12,
        "fifteen" => 15, "twenty" => 20, "thirty" => 30, "sixty" => 60,
        _ => int.Parse(Text, CultureInfo.InvariantCulture)
    };

    public static long Seconds(string Amount, string Unit) =>
        Parse(Amount) * (Unit.ToLowerInvariant()[0] switch { 'd' => 86400L, 'h' => 3600L, 'm' => 60L, _ => 1L });
}
