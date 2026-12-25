using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Boards;

[Id]
public readonly partial record struct OfficeId;

[Id]
public readonly partial record struct LockerId;

[Id]
public readonly partial record struct KeyId;

/// <summary>The office that the current scope may see. Without one it sees them all, like a worker.</summary>
public sealed class OfficeScope
{
    public OfficeId? Office { get; set; }
}

[Entity]
public sealed partial record Key(KeyId Id, string Holder)
{
    public static Key Create(string holder) => new(KeyId.New(), holder);
}

[Aggregate]
public closed partial record Locker(LockerId Id)
{
    public static Decision<Rented> Rent(LockerId id, OfficeId office, string label) => new Rented(id, office, label, []);

    public sealed partial record Rented(LockerId Id, OfficeId Office, string Label, EntityList<Key> Keys) : Locker(Id)
    {
        public Decision<Rented> Hand(string holder) => this with { Keys = Keys.With(Key.Create(holder)) };
    }
}

internal sealed class LockerConfiguration : IEntityTypeConfiguration<LockerRow>
{
    public void Configure(EntityTypeBuilder<LockerRow> locker) =>
        locker.HasConflict("no_ghosts", "locker.unknown_office", "There is no such office.");
}

/// <summary>Numbers that are never given twice. One whose decision is not saved leaves a gap.</summary>
[Service]
internal sealed class LockerNumbers(BoardsDb db)
{
    public Task<long> Next(CancellationToken cancellationToken) =>
        db.Database.SqlQuery<long>($"SELECT nextval('boards.locker_numbers') AS \"Value\"").SingleAsync(cancellationToken);
}

[Feature]
public static partial class RentNext
{
    public sealed record Command(LockerId Id, OfficeId Office);

    static async Task<Decision<Locker.Rented>> Handle(Command command, LockerNumbers numbers, CancellationToken cancellationToken) =>
        Locker.Rent(command.Id, command.Office, $"L-{await numbers.Next(cancellationToken)}");
}

[Specification]
public sealed partial record Labelled(string Label)
{
    Expression<Func<Locker.Rented, bool>> Criteria() => locker => locker.Label == Label;
}

[Feature]
public static partial class HandKey
{
    public sealed record Command(LockerId Id, string Holder);

    static Decision<Locker.Rented> Handle(Command command, [Load] Locker.Rented locker) => locker.Hand(command.Holder);
}

[Feature]
public static partial class HandKeyByLabel
{
    public sealed record Command(string Label, string Holder);

    static Decision<Locker.Rented> Handle(Command command, [Load<Labelled>] Locker.Rented locker) => locker.Hand(command.Holder);
}

[Feature]
public static partial class ListLockers
{
    public sealed record Query(string Label);

    static async Task<IReadOnlyList<string>> Handle(Query query, BoardsDb.Reads reads, CancellationToken cancellationToken) =>
        await reads.Lockers.Where(new Labelled(query.Label)).OrderBy(row => row.Id)
            .Select(row => row.Label + row.Keys.Count).ToListAsync(cancellationToken);
}

[Job("hand-keys")]
public static partial class HandKeys
{
    static Labelled Which() => new("batch");

    static IEnumerable<Decision<Locker.Rented>> Handle([Load<Labelled>(Max = 10)] IReadOnlyList<Locker.Rented> lockers) =>
        lockers.Select(locker => locker.Hand("job"));
}
