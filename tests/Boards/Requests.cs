using Ryoiki;

namespace Boards;

[Flags]
public enum Access
{
    Read = 1,
    Write = 2,
}

[Value<double>]
public sealed partial record Ratio;

/// <summary>Has a property that is not a parameter, so the serializer reads it as a whole.</summary>
public sealed record Extra(string First)
{
    public string? Second { get; init; }
}

/// <summary>Reads what .NET understands in more than one way. Everything can be in the query string as well.</summary>
[Feature(Verb.Post, "/readings"), Public]
public static partial class Readings
{
    public sealed record Query(
        decimal? Price, double? Number, Ratio? Ratio, int? Count, DateTimeOffset? At, DateOnly? Day, TimeOnly? Time, TimeSpan? Wait,
        Mood? Mood, Access? Access, Moment? Moment, List<double?>? Numbers, Dictionary<DateTimeOffset, float>? Series,
        Dictionary<Mood, int>? Moods, Extra? Extra);

    static string Handle(Query query) => FormattableString.Invariant(
        $"{query.Price}{query.Number}{query.Ratio}{query.Count}{query.At:O}{query.Day:O}{query.Time:O}{query.Wait:c}{query.Mood}{query.Access}{query.Moment}{query.Numbers?.Count}{query.Series?.Count}{query.Moods?.Count}{query.Extra}");
}

/// <summary>Defaults that JSON could not write are fine where there is no body.</summary>
[Feature(Verb.Get, "/defaults"), Public]
public static partial class Unlimited
{
    public sealed record Query(DateOnly From = default, double Most = double.PositiveInfinity);

    static string Handle(Query query) => FormattableString.Invariant($"{query.From:O} {query.Most}");
}

[Feature(Verb.Post, "/defaults/{size}"), Public]
public static partial class Defaults
{
    public sealed record Query(
        int Size = 20, string? Sort = "na\"me", Mood Mood = Mood.Tense, Mood? Other = Mood.Tense, decimal Rate = 1.10m, double Low = -2.5e30,
        long Least = long.MinValue, float Part = 0.1f, char Letter = '\'', bool On = true, int? None = null, Inner? Inner = null);

    public sealed record Inner(int Number = 7, string Text = "seven");

    static string Handle(Query query) => FormattableString.Invariant(
        $"{query.Size} {query.Sort ?? "-"} {query.Mood} {query.Other?.ToString() ?? "-"} {query.Rate} {query.Low} {query.Least} {query.Part} {query.Letter} {query.On} {query.None} {query.Inner}");
}
