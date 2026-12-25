using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Boards;

// Features whose responses are kept in memory.

[Id]
public readonly partial record struct DishId;

[Id]
public readonly partial record struct ShiftId;

[Aggregate]
public closed partial record Dish(DishId Id)
{
    public static Decision<Offered> Offer(DishId id, string name) => new Offered(id, name);

    public sealed partial record Offered(DishId Id, string Name) : Dish(Id)
    {
        public Decision<Offered> Rename(string name) => this with { Name = name };

        public Decision<Eaten> Eat() => new Eaten(Id, Name);

        public Decision<Removed<Offered>> Forget() => this.AsRemoved();
    }

    public sealed partial record Eaten(DishId Id, string Name) : Dish(Id);
}

/// <summary>Nobody sees what is eaten. That is the same for everyone, so responses about dishes can be kept.</summary>
internal sealed class DishConfiguration : IEntityTypeConfiguration<DishRow>
{
    public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<DishRow> dish) => dish.HasQueryFilter(row => row.State != "Eaten");
}

/// <summary>Is deleted a day after it has ended, without a decision.</summary>
[Workflow(KeepEnded = "1.00:00:00")]
public closed partial record Shift(ShiftId Id)
{
    public static Decision<Working> Begin(ShiftId id) => new Working(id);

    public sealed partial record Working(ShiftId Id) : Shift(Id)
    {
        [On(After = "08:00:00")]
        public Decision<Over> End() => new Over(Id);
    }

    public sealed partial record Over(ShiftId Id) : Shift(Id);
}

[Event("boards.dish-ordered")]
public sealed partial record DishOrdered(DishId Dish);

[On]
public static partial class ServeDish
{
    static Decision<Dish.Eaten> Handle(DishOrdered ordered, [Load(Key = nameof(DishOrdered.Dish))] Dish.Offered dish) => dish.Eat();
}

[Job("name-dish")]
public static partial class NameDish
{
    public sealed record Args(DishId Dish, string Name);

    static Decision<Dish.Offered> Handle(Args args, [Load(Key = nameof(Args.Dish))] Dish.Offered dish) => dish.Rename(args.Name);
}

/// <summary>Lets a test see how often a query really runs, and hold it up.</summary>
public sealed class Kitchen
{
    public int Runs { get; private set; }

    public bool IsOpen { get; set; } = true;

    /// <summary>What happens after a query has read its data.</summary>
    public Func<Task> Serve { get; set; } = () => Task.CompletedTask;

    public void Count() => Runs++;
}

public sealed class DuringOpeningHours(Kitchen kitchen) : IPolicy<ListDishes.Query>
{
    public ValueTask<bool> Allows(ICurrentUser user, ListDishes.Query message, CancellationToken cancellationToken) => new(kitchen.IsOpen);
}

[Feature(Verb.Get, "/dishes"), Require<DuringOpeningHours>, Cached("00:10:00", typeof(Dish))]
public static partial class ListDishes
{
    public sealed partial record Query(string? Word = null, double Least = 0, Cursor? Cursor = null, int Size = 20);

    public sealed record Item(DishId Id, string Name);

    static async Task<Result<Page<Item>>> Handle(Query query, BoardsDb.Reads reads, Kitchen kitchen, CancellationToken cancellationToken)
    {
        kitchen.Count();
        var page = await reads.Dishes.Where(row => query.Word == null || row.Name!.Contains(query.Word)).OrderBy(row => row.Name)
            .ToPage(query.Cursor, query.Size, row => new Item(row.Id, row.Name!), withTotal: true, cancellationToken: cancellationToken);
        await kitchen.Serve();
        return page;
    }
}

[Feature, Cached("00:10:00", typeof(Shift), typeof(Dish))]
public static partial class LookIntoKitchen
{
    public sealed partial record Query(DishId? Dish = null);

    public sealed record Response(int Shifts, string? Dish, string Language);

    static async Task<Result<Response>> Handle(Query query, BoardsDb.Reads reads, Kitchen kitchen, CancellationToken cancellationToken)
    {
        kitchen.Count();
        var dish = query.Dish is { } id ? await reads.Dishes.Where(row => row.Id == id).Select(row => row.Name).FirstOrDefaultAsync(cancellationToken) : null;
        return query.Dish is not null && dish is null
            ? new Error.NotFound("Dish")
            : new Response(await reads.Shifts.CountAsync(cancellationToken), dish, CultureInfo.CurrentUICulture.Name);
    }
}
