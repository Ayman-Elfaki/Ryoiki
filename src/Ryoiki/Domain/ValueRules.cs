using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Ryoiki;

/// <summary>Checks shared by generated <c>Parse</c> methods. Each returns a message, or null when the value is fine.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ValueRules
{
    public static string? Text(string value, int minLength, int maxLength, Regex? pattern)
    {
        if (value.Length < minLength)
        {
            return minLength == 1 ? "Must not be blank." : $"Must be at least {minLength} characters.";
        }

        if (maxLength > 0 && value.Length > maxLength)
        {
            return $"Must be at most {maxLength} characters.";
        }

        return value.Contains('\0') ? NullCharacter
            : pattern is not null && !Matches(pattern, value) ? "Is not in the expected format."
            : null;
    }

    /// <summary>Allowed in .NET and in JSON, but databases such as PostgreSQL cannot store it.</summary>
    public const string NullCharacter = "Must not contain a null character.";

    /// <summary>Text that takes longer than the pattern's time limit is made to do so, and nothing worth accepting.</summary>
    private static bool Matches(Regex pattern, string value)
    {
        try
        {
            return pattern.IsMatch(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public static string? Number(double value, double min, double max) =>
        !double.IsFinite(value) ? NotFinite : value < min ? AtLeast(min) : value > max ? AtMost(max) : null;

    /// <summary>A bound such as 0.1 is another number as a double, so a float is compared with the float that is meant.</summary>
    public static string? Number(float value, float min, float max) =>
        !float.IsFinite(value) ? NotFinite : value < min ? AtLeast(min) : value > max ? AtMost(max) : null;

    /// <summary>For decimals and whole numbers, which a double cannot tell apart once they have more than 15 digits.</summary>
    /// <param name="min">Null if there is none.</param>
    /// <param name="max">Null if there is none.</param>
    public static string? Number(decimal value, decimal? min, decimal? max) =>
        value < min ? AtLeast(min) : value > max ? AtMost(max) : null;

    private const string NotFinite = "Must be a finite number.";

    /// <summary>Written the same on every server, like the numbers that it is about.</summary>
    private static string AtLeast(IFormattable? min) => $"Must be at least {min?.ToString(null, CultureInfo.InvariantCulture)}.";

    private static string AtMost(IFormattable? max) => $"Must be at most {max?.ToString(null, CultureInfo.InvariantCulture)}.";
}
