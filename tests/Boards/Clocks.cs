using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ryoiki;

namespace Boards;

[Id]
public readonly partial record struct ClockId;

[Value<DateTime>]
public sealed partial record Stamp;

/// <summary>Every way to store a <see cref="DateTime"/>. The column of <c>Wall</c> is a <c>timestamp</c>.</summary>
[Aggregate]
public closed partial record Clock(ClockId Id)
{
    public static Decision<Stopped> Stop(ClockId id, DateTime at, DateTime? maybe, Stamp stamp, DateTime wall) => new Stopped(id, at, maybe, stamp, wall);

    public sealed partial record Stopped(ClockId Id, DateTime At, DateTime? Maybe, Stamp Stamp, DateTime Wall) : Clock(Id);
}

internal sealed class ClockConfiguration : IEntityTypeConfiguration<ClockRow>
{
    public void Configure(EntityTypeBuilder<ClockRow> clock)
    {
        clock.Property(row => row.Wall).HasColumnType("timestamp");

        // The database class has another name for it, and the last word.
        clock.Property(row => row.Maybe).HasColumnName("perhaps").HasComment("May be missing.");
    }
}

[Id]
public readonly partial record struct TeamId;

[Id]
public readonly partial record struct MemberId;

[Id]
public readonly partial record struct ChoreId;

[Entity]
public sealed partial record Member(MemberId Id, string Name)
{
    public static Member Create(string name) => new(MemberId.New(), name);
}

[Entity]
public sealed partial record Chore(ChoreId Id, string Name)
{
    public static Chore Create(string name) => new(ChoreId.New(), name);
}

/// <summary>Two lists of entities, which take more than one query to load.</summary>
[Aggregate]
public closed partial record Team(TeamId Id)
{
    public static Decision<Working> Form(TeamId id, NonEmpty<Member> members, params ReadOnlySpan<Chore> chores) => new Working(id, members, [.. chores]);

    public sealed partial record Working(TeamId Id, NonEmpty<Member> Members, EntityList<Chore> Chores) : Team(Id)
    {
        public Decision<Working> Add(Chore chore) => this with { Chores = Chores.With(chore) };
    }
}
