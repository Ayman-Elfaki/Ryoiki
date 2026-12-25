using System.Collections.Immutable;
using System.Linq.Expressions;
using Ryoiki;

namespace Boards;

public enum Mood
{
    Calm,
    Tense,
}

[Id]
public readonly partial record struct MemoId;

[Value<DateTimeOffset>]
public sealed partial record Moment;

[Value<string>(MaxLength = 100)]
public sealed partial record Phrase;

[Value<string>(Pattern = "^(a+)+$")]
public sealed partial record Slow;

/// <summary>Stored as JSON.</summary>
public sealed record Detail(string Text, Mood Mood, int? Number = null, string Kind = "plain", string? Remark = null, EquatableTags? Tags = null);

/// <summary>Compares what it holds, so that tests can.</summary>
public sealed record EquatableTags(ImmutableArray<string> Names, ImmutableArray<string?>? Blanks = null)
{
    public bool Equals(EquatableTags? other) => other is not null && Names.SequenceEqual(other.Names);

    public override int GetHashCode() => Names.Length;
}

[Aggregate]
public closed partial record Memo(MemoId Id)
{
    public static Decision<Written> Write(MemoId id, Moment at, Detail detail, string text = "") => new Written(id, at, detail, text);

    public sealed partial record Written(MemoId Id, Moment At, Detail Detail, string Text) : Memo(Id);
}

[Id]
public readonly partial record struct TrayId;

/// <summary>Has a list of values in every state, so its column is never null.</summary>
[Aggregate]
public closed partial record Tray(TrayId Id, ImmutableArray<string> Things)
{
    public static Decision<Filled> Fill(TrayId id, params ImmutableArray<string> things) => new Filled(id, things, 0);

    public sealed partial record Filled(TrayId Id, ImmutableArray<string> Things, int Moves) : Tray(Id, Things)
    {
        public Decision<Filled> Put(string thing) => this with { Things = Things.Add(thing) };

        public Decision<Filled> Copy() => this with { Things = [.. Things], Moves = Moves + 1 };
    }
}

[Specification]
public sealed partial record Saying(string Text)
{
    Expression<Func<Memo.Written, bool>> Criteria() => memo => memo.Text == Text;
}

/// <summary>Reads every kind of list from a request and says what arrived.</summary>
[Feature(Verb.Post, "/survey"), Public]
public static partial class Survey
{
    public sealed record Part(CardId Id, Phrase Phrase);

    public sealed record Query(
        string[] Names,
        List<Part>? Parts,
        ImmutableArray<CardId> Cards,
        ImmutableArray<int>? Numbers,
        List<List<int>>? Grid,
        IReadOnlyList<Part[]>? Groups,
        List<int?>? Gaps,
        IReadOnlyList<int?>? Holes,
        HashSet<Phrase>? Phrases,
        byte[]? Bytes,
        Dictionary<string, Part>? More,
        Slow? Slow,
        Dictionary<string, string>? Labels,
        List<string?>? Notes,
        IReadOnlyDictionary<string, List<string>>? Index,
        Dictionary<string, string?>? Blanks,
        List<Dictionary<string, string>>? Rows,
        Box? Box);

    /// <summary>Not a record class, so the serializer reads it as a whole.</summary>
    public readonly record struct Box(string[] Labels, List<string?>? Notes);

    static string Handle(Query query) => string.Join(' ',
        query.Names.Sum(name => name.Length),
        query.Parts?.Sum(part => part.Phrase.Value.Length),
        query.Cards.Count(card => card.Value != Guid.Empty),
        query.Numbers?.Sum(),
        query.Grid?.Sum(row => row.Sum()),
        query.Groups?.Sum(group => group.Sum(part => part.Phrase.Value.Length)),
        query.Gaps?.Count(gap => gap is null),
        query.Holes?.Count(hole => hole is null),
        query.Phrases?.Count,
        query.Bytes?.Length,
        query.More?.Sum(part => part.Value.Phrase.Value.Length));
}

[Feature(Verb.Get, "/survey"), Public]
public static partial class Tally
{
    public sealed record Query(int[] Numbers, List<Mood>? Moods);

    static int Handle(Query query) => query.Numbers.Sum() + (query.Moods?.Count ?? 0);
}
