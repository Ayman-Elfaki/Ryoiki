using System.Collections.Immutable;
using System.Linq.Expressions;
using Ryoiki;

namespace Boards;

[Id]
public readonly partial record struct SlideId;

[Id]
public readonly partial record struct NoteId;

public enum Look
{
    Plain,
    Loud,
    Quiet,
}

[Entity]
public sealed partial record SlideNote(NoteId Id, string Text)
{
    public static SlideNote Create(string text) => new(NoteId.New(), text);
}

[Event("boards.slide_moved")]
public sealed partial record SlideMoved(SlideId SlideId, int To);

[Event("boards.slide_removed")]
public sealed partial record SlideRemoved(SlideId SlideId, int Notes);

/// <summary>Slides have an order, which only makes sense if all of them agree on it.</summary>
[Aggregate]
public closed partial record Slide(SlideId Id)
{
    public static readonly DomainError Fixed = new("slide.fixed", "The first slide stays where it is.");

    public static Decision<Shown> Show(SlideId id, int position, Look look = Look.Plain, params ReadOnlySpan<SlideNote> notes) =>
        new Shown(id, position, look, [.. notes]);

    public sealed partial record Shown(SlideId Id, int Position, Look Look, EntityList<SlideNote> Notes) : Slide(Id)
    {
        public Decision<Shown> MoveTo(int position) =>
            Position == 0 && position != 0 ? Fixed : (this with { Position = position }).Raise(new SlideMoved(Id, position));

        public Decision<Hidden> Hide() => new Hidden(Id);

        public Decision<Removed<Shown>> Remove() => Position == 0 ? Fixed : this.AsRemoved().Raise(new SlideRemoved(Id, Notes.Count));
    }

    public sealed partial record Hidden(SlideId Id) : Slide(Id)
    {
        public Decision<Removed<Hidden>> Remove() => this.AsRemoved().Raise(new SlideRemoved(Id, 0));
    }
}

[Specification]
public sealed partial record HiddenOnes
{
    Expression<Func<Slide.Hidden, bool>> Criteria() => slide => true;
}

[Specification]
public sealed partial record AnyOf(IReadOnlyList<SlideId> Ids)
{
    Expression<Func<Slide.Shown, bool>> Criteria() => slide => Ids.Contains(slide.Id);
}

// The same question to other collections, because C# and EF Core treat each in its own way.

[Specification]
public sealed partial record AnyOfArray(SlideId[] Ids)
{
    Expression<Func<Slide, bool>> Criteria() => slide => Ids.Contains(slide.Id);
}

[Specification]
public sealed partial record AnyOfImmutable(ImmutableArray<SlideId> Ids)
{
    Expression<Func<Slide.Shown, bool>> Criteria() => slide => Ids.Contains(slide.Id);
}

[Specification]
public sealed partial record AnyOfNonEmpty(NonEmpty<SlideId> Ids)
{
    Expression<Func<Slide.Shown, bool>> Criteria() => slide => Ids.Contains(slide.Id);
}

[Specification]
public sealed partial record LooksLike(Look[] Looks, List<string> Texts, HashSet<int> Positions)
{
    Expression<Func<Slide.Shown, bool>> Criteria() => slide =>
        Looks.Contains(slide.Look) && Positions.Contains(slide.Position) && slide.Notes.Any(note => Texts.Contains(note.Text));
}

[Feature]
public static partial class ArrangeSlides
{
    public sealed record Command(IReadOnlyList<SlideId> Ids);

    public sealed record Response(IReadOnlyList<int> Positions);

    static async Task<AllOrNothing<Slide.Shown>> Handle(Command command, [Load<AnyOf>(Max = 10)] IReadOnlyList<Slide.Shown> slides, Pause pause)
    {
        await pause.Reached();
        return slides.Count == command.Ids.Count
            ? command.Ids.Select((id, position) => slides.Single(slide => slide.Id == id).MoveTo(position)).AllOrNothing()
            : new Error.NotFound("slide");
    }

    static Response Respond(IReadOnlyList<Slide.Shown> slides) => new([.. slides.Select(slide => slide.Position)]);
}

/// <summary>What a tuple with lists decides. Each test supplies its own.</summary>
public sealed class SlidePlan
{
    public Func<IReadOnlyList<Slide.Shown>, (Decision<Slide.Hidden>, AllOrNothing<Slide.Shown>, AllOrNothing<Slide.Shown>)>? Decide { get; set; }
}

[Feature]
public static partial class ReplaceSlides
{
    public sealed record Command(IReadOnlyList<SlideId> Ids);

    public sealed record Response(SlideId Hidden, int Moved, int Added);

    static (Decision<Slide.Hidden>, AllOrNothing<Slide.Shown>, AllOrNothing<Slide.Shown>) Handle(
        Command command, [Load<AnyOf>(Max = 10)] IReadOnlyList<Slide.Shown> slides, SlidePlan plan) => plan.Decide!(slides);

    static Response Respond(Slide.Hidden hidden, IReadOnlyList<Slide.Shown> moved, IReadOnlyList<Slide.Shown> added) =>
        new(hidden.Id, moved.Count, added.Count);
}

/// <summary>Moves everything up, or nothing.</summary>
[Job("close-gap")]
public static partial class CloseGap
{
    public sealed record Args(IReadOnlyList<SlideId> Ids);

    static AllOrNothing<Slide.Shown> Handle(Args args, [Load<AnyOf>(Max = 10)] IReadOnlyList<Slide.Shown> slides) =>
        slides.Select(slide => slide.MoveTo(slide.Position - 1)).AllOrNothing();
}

[Feature]
public static partial class RemoveSlide
{
    public sealed record Command(SlideId Id, long? Version);

    public sealed record Response(int Position);

    static async Task<Decision<Removed<Slide.Shown>>> Handle(Command command, [Load(Version = "Version")] Slide.Shown slide, Pause pause)
    {
        await pause.Reached();
        return slide.Remove();
    }

    static Response Respond(Removed<Slide.Shown> slide) => new(slide.State.Position);
}

[Feature]
public static partial class RemoveSlides
{
    public sealed record Command(IReadOnlyList<SlideId> Ids);

    static AllOrNothing<Removed<Slide.Shown>> Handle(Command command, [Load<AnyOf>(Max = 10)] IReadOnlyList<Slide.Shown> slides) =>
        slides.Select(slide => slide.Remove()).AllOrNothing();
}

/// <summary>Removes and changes, which must not be the same slide.</summary>
[Feature]
public static partial class RemoveAndMove
{
    public sealed record Command(SlideId Id, SlideId Other);

    static (Decision<Removed<Slide.Shown>>, Decision<Slide.Shown>) Handle(
        Command command, [Load(Key = "Id")] Slide.Shown slide, [Load(Key = "Other")] Slide.Shown other) => (slide.Remove(), other.MoveTo(9));
}

/// <summary>Cleans up one by one.</summary>
[Job("sweep")]
public static partial class Sweep
{
    static IEnumerable<Decision<Removed<Slide.Hidden>>> Handle([Load<HiddenOnes>(Max = 10)] IReadOnlyList<Slide.Hidden> slides) =>
        slides.Select(slide => slide.Remove());
}
