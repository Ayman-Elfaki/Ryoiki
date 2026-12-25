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

/// <summary>
/// "Nobody else has this table at that time" is not something that one reservation can know. The database can, with two constraints.
/// <para>
/// <c>reservations_overlap</c> keeps visits from overlapping. EF Core does not know this kind, so it is in the migration <c>NoOverlaps</c>. It
/// has no error of its own on purpose: <c>RetryOnConflict</c> starts over after a conflict without a name. So whoever loses a race for a table
/// looks again and gets another one, and only hears that the restaurant is full if it is.
/// </para>
/// <para>
/// The unique index below is about people instead of plans. Guests who stay too long still sit there, although their time is over.
/// </para>
/// </summary>
public sealed partial class ReservationsDb(DbContextOptions<ReservationsDb> options) : ModuleDbContext(options)
{
    protected override void OnRowsConfigured(ModelBuilder builder)
    {
        builder.Entity<ReservationRow>(reservation =>
        {
            reservation.HasIndex(row => row.Table).IsUnique().HasFilter($"state = '{nameof(Reservation.Seated)}'")
                .HasConflict("table.occupied", "Other guests still sit there.");
            reservation.HasIndex(row => row.StartsAt);
            reservation.HasIndex(row => row.Guest);
        });
        builder.Entity<WaitlistEntryRow>().HasIndex(row => new { row.Guest, row.Evening }).IsUnique()
            .HasFilter($"state = '{nameof(WaitlistEntry.Waiting)}'")
            .HasConflict("waitlist.joined", "You are already on the list for this evening.");
    }
}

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
