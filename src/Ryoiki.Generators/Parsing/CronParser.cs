using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Ryoiki.Generators.Parsing;

/// <summary>Finds cron expressions that Cronos, which runs them, would reject or never find a day for.</summary>
internal static class CronParser
{
    private static readonly string[] Months = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    private static readonly string[] Days = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    private static readonly Field[] Fields =
    [
        new("minute", 0, 59, []), new("hour", 0, 23, []), new("day of the month", 1, 31, []), new("month", 1, 12, Months),
        new("day of the week", 0, 7, Days),
    ];

    /// <summary>How many days each month can have.</summary>
    private static readonly int[] Lengths = [31, 29, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];

    /// <summary>What is wrong with the expression, or null.</summary>
    public static string? Problem(string expression)
    {
        var parts = expression.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length != Fields.Length
            ? "it needs five fields"
            : Fields.Zip(parts, (field, part) => IsValid(field, part) ? null : $"'{part}' is not a valid {field.Name}")
                .FirstOrDefault(problem => problem is not null)
                ?? (HasDay(parts[2], parts[3]) ? null : "none of its months ever has such a day");
    }

    private static bool HasDay(string days, string months)
    {
        var longest = months.Split(',').SelectMany(item => Values(Fields[3], item)).Max(month => Lengths[month - 1]);
        return days.Split(',').SelectMany(DaysNeeded).Min() <= longest;
    }

    /// <summary>How many days a month needs for each day that the item allows.</summary>
    private static IEnumerable<int> DaysNeeded(string item)
    {
        var day = item.ToUpperInvariant().TrimEnd('W');
        return day == "L" ? [1]
            : day.StartsWith("L-", StringComparison.Ordinal) ? [Number(day.Substring(2)) + 1]
            : Values(Fields[2], day);
    }

    /// <summary>What a valid item stands for. A range whose end comes before its start goes on after the last value.</summary>
    private static IEnumerable<int> Values(Field field, string item)
    {
        var parts = item.Split('/');
        var ends = parts[0] is "*" or "?" ? [field.First, field.Last] : parts[0].Split('-').Select(Value).ToArray();
        var step = parts.Length == 2 ? Number(parts[1]) : 1;
        var size = field.Last - field.First + 1;
        var last = ends.Length == 2 ? ends[1] : parts.Length == 2 ? field.Last : ends[0];
        for (var value = ends[0]; value <= (last < ends[0] ? last + size : last); value += step)
        {
            yield return value > field.Last ? value - size : value;
        }

        int Value(string text)
        {
            var name = Array.FindIndex(field.Names, name => name.Equals(text, StringComparison.OrdinalIgnoreCase));
            return name < 0 ? Number(text) : field.First + name;
        }
    }

    private static int Number(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static bool IsValid(Field field, string text)
    {
        var items = text.Split(',');
        return items.All(item => IsItem(field, item, isAlone: items.Length == 1));
    }

    private static bool IsItem(Field field, string item, bool isAlone)
    {
        var parts = item.Split('/');
        if (parts.Length > 2 || (parts.Length == 2 && !IsNumber(parts[1], 1, field.Last)))
        {
            return false;
        }

        if (parts[0] is "*" or "?")
        {
            return isAlone;
        }

        var ends = parts[0].Split('-');
        return (ends.Length <= 2 && ends.All(end => IsValue(field, end))) || (parts.Length == 1 && isAlone && IsSpecial(field, item));
    }

    /// <summary>The last day (L), the nearest weekday (W) and the nth weekday of a month (#).</summary>
    private static bool IsSpecial(Field field, string item)
    {
        var text = item.ToUpperInvariant();
        if (field.Name == "day of the month")
        {
            var day = text.EndsWith("W", StringComparison.Ordinal) ? text.Substring(0, text.Length - 1) : text;
            return day == "L" || (day.StartsWith("L-", StringComparison.Ordinal) && IsNumber(day.Substring(2), 0, 30))
                || (day != text && IsValue(field, day));
        }

        return field.Name == "day of the week" && text.Length > 1
            && ((text.EndsWith("L", StringComparison.Ordinal) && IsValue(field, text.Substring(0, text.Length - 1)))
                || (text.Split('#') is [var weekday, var nth] && IsValue(field, weekday) && IsNumber(nth, 1, 5)));
    }

    private static bool IsValue(Field field, string text) =>
        IsNumber(text, field.First, field.Last) || field.Names.Contains(text, StringComparer.OrdinalIgnoreCase);

    private static bool IsNumber(string text, int first, int last) =>
        text.Length is 1 or 2 && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && value >= first && value <= last;

    private sealed record Field(string Name, int First, int Last, string[] Names);
}
