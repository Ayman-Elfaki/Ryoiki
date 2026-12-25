using System.Collections.Immutable;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Ryoiki.EntityFrameworkCore;

namespace Ryoiki.Benchmarks;

// The module that is measured. Small, but with everything that costs something: children, a JSON column, events and jobs.

[Module("bench")]
public static partial class BenchModule;

public sealed partial class BenchDb(DbContextOptions<BenchDb> options) : ModuleDbContext(options);

[Id]
public readonly partial record struct BasketId;

[Id]
public readonly partial record struct ItemId;

[Value<string>(MaxLength = 100)]
public sealed partial record Label;

[Value<int>(Min = 1)]
public sealed partial record Amount;

/// <summary>Has no identity, so it is stored as JSON.</summary>
public sealed record Note(string Text, int Rank);

[Entity]
public sealed partial record Item(ItemId Id, Label Label, Amount Amount)
{
    public static Item Create(Label label, Amount amount) => new(ItemId.New(), label, amount);
}

[Aggregate]
public closed partial record Basket(BasketId Id)
{
    public static Decision<Open> Start(BasketId id, Label label, EntityList<Item> items, ImmutableArray<Note> notes) => new Open(id, label, 0, items, notes);

    public sealed partial record Open(BasketId Id, Label Label, int Count, EntityList<Item> Items, ImmutableArray<Note> Notes) : Basket(Id)
    {
        public Decision<Open> Increase() => this with { Count = Count + 1 };

        public Decision<Open> Announce() => (this with { Count = Count + 1 }).Raise(new Plain(Count));

        public Decision<Closed> Close() => new Closed(Id, Label, Count);
    }

    public sealed partial record Closed(BasketId Id, Label Label, int Count) : Basket(Id);
}

[Id]
public readonly partial record struct CrewId;

/// <summary>Two lists of entities take more than one query to load.</summary>
[Aggregate]
public closed partial record Crew(CrewId Id)
{
    public static Decision<Working> Form(CrewId id, EntityList<Item> tools, EntityList<Item> supplies) => new Working(id, tools, supplies);

    public sealed partial record Working(CrewId Id, EntityList<Item> Tools, EntityList<Item> Supplies) : Crew(Id);
}

[Id]
public readonly partial record struct ParcelId;

[Event("bench.parcel_moved")]
public sealed partial record ParcelMoved(ParcelId ParcelId);

/// <summary>Has a timeout, but no deadline of its own.</summary>
[Workflow]
public closed partial record Parcel(ParcelId Id)
{
    [On]
    public static Decision<Moving> Send(ParcelMoved moved) => new Moving(moved.ParcelId, 0);

    public sealed partial record Moving(ParcelId Id, int Steps) : Parcel(Id)
    {
        [On]
        public Decision<Moving> Move(ParcelMoved moved) => this with { Steps = Steps + 1 };

        [On(After = "10:00:00")]
        public Decision<Lost> Lose() => new Lost(Id);
    }

    public sealed partial record Lost(ParcelId Id) : Parcel(Id);
}

[Specification]
public sealed partial record Labelled(Label Label)
{
    Expression<Func<Basket.Open, bool>> Criteria() => basket => basket.Label == Label;
}

/// <summary>Looks at every child.</summary>
[Specification]
public sealed partial record Lacking(Label Label)
{
    Expression<Func<Basket.Open, bool>> Criteria() => basket => !basket.Items.Any(item => item.Label == Label);
}

/// <summary>A rule made of another one.</summary>
[Specification]
public sealed partial record BusyWith(Label Label, int Least)
{
    Expression<Func<Basket.Open, bool>> Criteria() => basket => new Labelled(Label).IsSatisfiedBy(basket) && basket.Count >= Least;
}

/// <summary>Changes one aggregate and causes nothing else.</summary>
[Feature]
public static partial class Increase
{
    public sealed record Command(BasketId Id);

    static Decision<Basket.Open> Handle(Command command, [Load] Basket.Open basket) => basket.Increase();
}

/// <summary>The same with an event.</summary>
[Feature]
public static partial class Announce
{
    public sealed record Command(BasketId Id);

    static Decision<Basket.Open> Handle(Command command, [Load] Basket.Open basket) => basket.Announce();
}

/// <summary>Commits one decision after another.</summary>
[Feature]
public static partial class IncreaseAll
{
    public sealed record Command(Label Label);

    static IEnumerable<Decision<Basket.Open>> Handle(Command command, [Load<Labelled>(Max = 1000)] IReadOnlyList<Basket.Open> baskets) =>
        baskets.Select(basket => basket.Increase());
}

[Feature]
public static partial class ListBaskets
{
    public sealed record Query(Cursor? Cursor, int Size);

    public sealed record Line(BasketId Id, int Count);

    static Task<Result<Page<Line>>> Handle(Query query, BenchDb.Reads reads, CancellationToken cancellationToken) =>
        reads.Baskets.OrderByDescending(row => row.Count).ToPage(
            query.Cursor, query.Size, row => new Line(row.Id, row.Count), cancellationToken: cancellationToken);
}

[Event("bench.plain")]
public sealed partial record Plain(int Number);

[Event("bench.keyed", Key = nameof(Thing))]
public sealed partial record Keyed(int Thing, int Number);

[On]
public static partial class OnPlain
{
    static void Handle(Plain plain) => Interlocked.Increment(ref Handlers.Count);
}

[On]
public static partial class OnKeyed
{
    static void Handle(Keyed keyed) => Interlocked.Increment(ref Handlers.Count);
}

[Job("bench-job")]
public static partial class Work
{
    public sealed record Args(int Number);

    static void Handle(Args args)
    {
    }
}
