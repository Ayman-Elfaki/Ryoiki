using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Restaurant.Reservations.Contracts;
using Restaurant.Reservations.Domain;
using Ryoiki;

namespace Restaurant.Reservations.Features;

/// <summary>Everything that whoever stands at the door has to know.</summary>
[Feature(Verb.Get, "/board"), Require<Staff>]
public static partial class GetBoard
{
    public sealed partial record Query(DateOnly Evening);

    public sealed record Response(
        DateTimeOffset Opens, DateTimeOffset Closes, IReadOnlyList<TableItem> Tables, IReadOnlyList<Visit> Visits, int Waiting);

    /// <param name="Guest">Null for those who came without a reservation.</param>
    public sealed record Visit(
        ReservationId Id, string State, GuestId? Guest, GuestName Name, PartySize Party, TableId? Table, DateTimeOffset StartsAt, DateTimeOffset? EndsAt,
        DateTimeOffset? SeatedAt, ReleaseReason? Reason);

    static async Task<Response> Handle(
        Query query, ReservationsDb.Reads reads, IFloorLookup floor, IOptions<OpeningHours> hours, CancellationToken cancellationToken)
    {
        var from = new DateTimeOffset(query.Evening, TimeOnly.MinValue, TimeSpan.Zero);
        var until = from.AddDays(1);
        return new(
            new(query.Evening, hours.Value.Opens, TimeSpan.Zero),
            new(query.Evening, hours.Value.Closes, TimeSpan.Zero),
            await floor.Tables(cancellationToken),
            await reads.Reservations.Where(row => row.StartsAt >= from && row.StartsAt < until).OrderBy(row => row.StartsAt).ThenBy(row => row.Id)
                .Select(row => new Visit(
                    row.Id, row.State, row.Guest, row.Name, row.Party, row.Table, row.StartsAt, row.EndsAt, row.SeatedAt, row.Reason))
                .ToListAsync(cancellationToken),
            await reads.WaitlistEntries.Where(new WaitingFor(query.Evening)).CountAsync(cancellationToken));
    }
}

[Feature(Verb.Post, "/reservations/{id}/seat"), Require<Staff>]
public static partial class SeatParty
{
    public sealed partial record Command([Traced] ReservationId Id);

    static Decision<Reservation.Seated> Handle(Command command, [Load] Reservation.Confirmed reservation, TimeProvider clock) =>
        reservation.Seat(clock.GetUtcNow());
}

[Feature(Verb.Post, "/reservations/{id}/finish"), Require<Staff>]
public static partial class FinishVisit
{
    public sealed partial record Command([Traced] ReservationId Id);

    static Decision<Reservation.Finished> Handle(Command command, [Load] Reservation.Seated reservation, TimeProvider clock) =>
        reservation.Finish(clock.GetUtcNow());
}

/// <summary>
/// The staff see the room, so they choose the table. It has to be free for a whole visit, because the next guests have been promised it. The
/// question here is asked for a good answer. That it stays true until the commit is up to the database.
/// </summary>
[Feature(Verb.Post, "/walk-ins", RetryOnConflict = 1), Require<Staff>]
public static partial class SeatWalkIn
{
    public sealed partial record Command(TableId Table, GuestName Name, PartySize Party);

    public sealed record Response(ReservationId Id);

    static async Task<Decision<Reservation.Seated>> Handle(
        Command command, ReservationsDb.Reads reads, IFloorLookup floor, TimeProvider clock, CancellationToken cancellationToken)
    {
        if ((await floor.Tables(cancellationToken)).SingleOrDefault(table => table.Id == command.Table) is not { } table)
        {
            return new Error.NotFound("table");
        }

        if (!table.IsInService || table.Seats < command.Party)
        {
            return ReservationErrors.TableUnfit;
        }

        var now = clock.GetUtcNow();
        var slot = new Slot(table.Id, now, now + Seating.Visit);
        return await reads.Reservations.AnyAsync(
            row => row.Table == slot.Table && (row.State == nameof(Reservation.Seated)
                || (TableFinder.Occupying.Contains(row.State) && row.StartsAt < slot.EndsAt && row.EndsAt > slot.StartsAt)),
            cancellationToken)
            ? ReservationErrors.TableTaken
            : Reservation.WalkIn(ReservationId.New(), command.Name, command.Party, slot);
    }

    static Response Respond(Reservation.Seated reservation) => new(reservation.Id);
}
