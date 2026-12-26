using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Assister.Tests;

internal static class TestStartup
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Direct handler tests bypass AddAssisterServices. Match its cache
        // capacity so parallel tests do not constantly recompile the same rules.
        if (Regex.CacheSize is > 0 and < 128) Regex.CacheSize = 128;
    }
}
