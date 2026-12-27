using System.Text.Json;

namespace Assister.Modules.HomeAssistant;

internal static class LightColors
{
    // Full-intensity RGB keeps the requested hue separate from lamp brightness.
    private static readonly Dictionary<string, int[]> Palette = new(StringComparer.Ordinal)
    {
        ["red"] = [255, 0, 0], ["orange"] = [255, 128, 0], ["amber"] = [255, 191, 0],
        ["yellow"] = [255, 255, 0], ["lime"] = [128, 255, 0], ["green"] = [0, 255, 0],
        ["turquoise"] = [64, 255, 237], ["cyan"] = [0, 255, 255], ["aqua"] = [0, 255, 255],
        ["light blue"] = [128, 204, 255], ["blue"] = [0, 0, 255], ["purple"] = [128, 0, 255],
        ["violet"] = [180, 0, 255], ["magenta"] = [255, 0, 255], ["pink"] = [255, 105, 180],
        ["hot pink"] = [255, 0, 128], ["white"] = [255, 255, 255]
    };

    public static bool Supports(string? Name) => Name != null && Palette.ContainsKey(Name);
    public static int[] Rgb(string Name) => [.. Palette[Name]];

    public static bool Matches(string Name, JsonElement State)
    {
        if (!State.TryGetProperty("attributes", out var Attributes) ||
            !Attributes.TryGetProperty("rgb_color", out var Rgb) ||
            Rgb.ValueKind != JsonValueKind.Array || Rgb.GetArrayLength() != 3) return false;

        // HA converts HS and XY devices back to RGB. Allow rounding and scaling,
        // but never confirm a color from power alone.
        Span<int> Actual = stackalloc int[3];
        for (var Index = 0; Index < 3; Index++)
            if (Rgb[Index].ValueKind != JsonValueKind.Number || !Rgb[Index].TryGetInt32(out Actual[Index])
                || Actual[Index] is < 0 or > 255) return false;
        var Peak = Math.Max(Actual[0], Math.Max(Actual[1], Actual[2]));
        if (Peak == 0) return false;
        var Expected = Palette[Name];
        for (var Index = 0; Index < 3; Index++)
            if (Math.Abs(Actual[Index] * 255.0 / Peak - Expected[Index]) > 16) return false;
        return true;
    }
}
