using System.Linq.Expressions;
using Ryoiki;

namespace Boards;

[Id]
public readonly partial record struct TripId;

[Id]
public readonly partial record struct HaltId;

/// <summary>Every kind of value that can be in columns of its own. Only a planned trip has one.</summary>
[Columns]
public sealed record Plan(DateOnly Day, int Seats, TripId? Follows, WareName? Guide, Grade Grade, bool IsQuiet, DateTimeOffset? Leaves, Since? Since = null)
{
    /// <summary>Computed, so there is no column for it.</summary>
    public bool IsLarge => Seats > 10;
}

/// <summary>Every trip has one, and only a part of it may be missing.</summary>
[Columns]
public sealed record Leader(WareName Name, string? Phone);

[Columns]
public sealed record Place(string Town, int? Platform);

[Entity]
public sealed partial record Halt(HaltId Id, Place Place, Place? Detour)
{
    public static Halt At(string town, int? platform = null, string? detour = null) =>
        new(HaltId.New(), new(town, platform), detour is null ? null : new(detour, null));

    public Halt From(int platform) => this with { Place = Place with { Platform = platform } };

    public Halt Straight() => this with { Detour = null };
}

[Aggregate]
public closed partial record Trip(TripId Id)
{
    public static Decision<Planned> Start(TripId id, Leader leader, Plan plan, params ReadOnlySpan<Halt> halts) => new Planned(id, leader, plan, [.. halts]);

    public sealed partial record Planned(TripId Id, Leader Leader, Plan Plan, EntityList<Halt> Halts) : Trip(Id)
    {
        public Decision<Planned> Change(Func<Plan, Plan> change) => this with { Plan = change(Plan) };

        public Decision<Planned> Reroute(Func<Halt, Halt> change) => this with { Halts = [.. Halts.Select(change)] };

        public Decision<Postponed> Postpone(Plan? instead = null) => new Postponed(Id, Leader, instead);
    }

    public sealed partial record Postponed(TripId Id, Leader Leader, Plan? Plan) : Trip(Id)
    {
        public Decision<Planned> Resume(Plan plan) => new Planned(Id, Leader, plan, []);
    }
}

[Specification]
public sealed partial record Suits(DateOnly From, string Guide, string Town)
{
    Expression<Func<Trip.Planned, bool>> Criteria() => trip =>
        trip.Plan.Day >= From && trip.Plan.Guide != null && trip.Plan.Guide.Value.StartsWith(Guide) && trip.Halts.Any(halt => halt.Place.Town == Town);
}
