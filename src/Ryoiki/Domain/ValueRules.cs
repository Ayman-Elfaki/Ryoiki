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

        return pattern is not null && !pattern.IsMatch(value) ? "Is not in the expected format." : null;
    }

    public static string? Number(double value, double min, double max) =>
        double.IsNaN(value) ? "Must be a number."
        : value < min ? $"Must be at least {min}."
        : value > max ? $"Must be at most {max}."
        : null;
}
