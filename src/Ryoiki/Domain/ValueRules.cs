using System.ComponentModel;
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
        !double.IsFinite(value) ? "Must be a finite number."
        : value < min ? $"Must be at least {min}."
        : value > max ? $"Must be at most {max}."
        : null;
}
