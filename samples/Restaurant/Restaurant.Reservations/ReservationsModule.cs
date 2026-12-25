using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Restaurant.Floor.Contracts;
using Restaurant.Reservations.Contracts;
using Restaurant.Reservations.Domain;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Restaurant.Reservations;

[Module("reservations"), Require<SignedIn>]
public static partial class ReservationsModule
{
    static partial void OnConfigureServices(IServiceCollection services) =>
        services.AddOptions<OpeningHours>().BindConfiguration("Restaurant:Hours");
}

/// <summary>What the generator cannot know about its tables is in <c>Persistence.cs</c>.</summary>
public sealed partial class ReservationsDb(DbContextOptions<ReservationsDb> options) : ModuleDbContext(options);

/// <summary>The tables of one evening, and who has them.</summary>
internal sealed class Evening(DateOnly date, IReadOnlyList<DateTimeOffset> times, IReadOnlyList<TableItem> tables, IReadOnlyList<Slot> taken)
{
    public DateOnly Date => date;

    /// <summary>When a visit can still begin.</summary>
    public IReadOnlyList<DateTimeOffset> Times => times;

    public Slot? Find(PartySize party, DateTimeOffset startsAt) => Seating.Choose(tables, taken, party, startsAt);
}

/// <summary>
/// What it finds is free now, and may be taken a moment later. That is for the constraint to say, so nothing is locked here.
/// </summary>
[Service]
internal sealed class TableFinder(ReservationsDb.Reads reads, IFloorLookup floor, IOptions<OpeningHours> hours, TimeProvider clock)
{
    /// <summary>The states that occupy a table. The migration <c>NoOverlaps</c> names the same ones.</summary>
    public static readonly string[] Occupying = [nameof(Reservation.Held), nameof(Reservation.Confirmed), nameof(Reservation.Seated)];

    /// <param name="except">Its own table is no obstacle for a reservation that looks for another one.</param>
    public async Task<Evening> Look(DateOnly evening, CancellationToken cancellationToken, ReservationId? except = null)
    {
        var from = new DateTimeOffset(evening, TimeOnly.MinValue, TimeSpan.Zero);
        var until = from.AddDays(1) + Seating.Visit;
        var taken = await reads.Reservations
            .Where(row => Occupying.Contains(row.State) && row.StartsAt < until && row.EndsAt > from && (except == null || row.Id != except))
            .Select(row => new Slot(row.Table!.Value, row.StartsAt, row.EndsAt!.Value))
            .ToListAsync(cancellationToken);
        var now = clock.GetUtcNow();
        return new Evening(evening, [.. hours.Value.Times(evening).Where(time => time > now)], await floor.Tables(cancellationToken), taken);
    }
}
