using System;
using System.Globalization;

namespace Ryoiki.Generators.Parsing;

/// <summary>Reads the durations of <c>Every</c> and <c>After</c>.</summary>
internal static class Duration
{
    /// <summary>How to write one. TimeSpan takes "24:00:00" and "30" for days, which nobody means.</summary>
    public const string Format = "Write hours:minutes:seconds, with days in front if there are any: \"00:05:00\" is five minutes and \"1.00:00:00\" a day";

    public static bool TryParse(string text, out TimeSpan duration) =>
        TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out duration) && duration > TimeSpan.Zero && text.Contains(":");
}
