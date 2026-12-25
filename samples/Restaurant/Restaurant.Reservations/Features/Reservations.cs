using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Restaurant.Reservations.Contracts;
using Restaurant.Reservations.Domain;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Restaurant.Reservations.Features;

/// <summary>Anyone may look, before they say who they are.</summary>
[Feature(Verb.Get, "/times"), Public]
public static partial class GetFreeTimes
{
    public sealed partial record Query(DateOnly Evening, PartySize Party);

    public sealed record Response(DateOnly Evening, IReadOnlyList<Item> Times);

    public sealed record Item(DateTimeOffset StartsAt, bool IsFree);

    static async Task<Response> Handle(Query query, TableFinder finder, CancellationToken cancellationToken)
    {
        var evening = await finder.Look(query.Evening, cancellationToken);
        return new(query.Evening, [.. evening.Times.Select(time => new Item(time, evening.Find(query.Party, time) is not null))]);
    }
}

/// <summary>
/// The guest chooses a time and not a table. If someone else takes the table in the same moment, this starts over and finds another one, so
/// two guests who are equally fast both get a table as long as there are two.
/// </summary>
[Feature(Verb.Post, "/reservations", RetryOnConflict = 3)]
public static partial class BookTable
{
    public sealed partial record Command(DateTimeOffset StartsAt, PartySize Party);

    public sealed record Response(ReservationId Id, DateTimeOffset HeldUntil);

    static IEnumerable<Violation> Validate(Command command, IOptions<OpeningHours> hours, TimeProvider clock) =>
        hours.Value.Check(command.StartsAt, clock.GetUtcNow());

    static async Task<Decision<Reservation.Held>> Handle(
        Command command, ICurrentUser user, IGuestLookup guests, TableFinder finder, TimeProvider clock, CancellationToken cancellationToken)
    {
        var id = user.Id<GuestId>();
        return await guests.Find(id, cancellationToken) switch
        {
            null => ReservationErrors.UnknownGuest,
            { IsWelcome: false } => ReservationErrors.Barred,
            var guest => (await finder.Look(command.StartsAt.Evening(), cancellationToken)).Find(command.Party, command.StartsAt) is { } slot
                ? Reservation.Hold(ReservationId.New(), id, guest.Name, command.Party, slot, clock.GetUtcNow() + Seating.HoldFor)
                : ReservationErrors.Full,
        };
    }

    static Created<Response> Respond(Reservation.Held reservation) => new($"/reservations/{reservation.Id}", new(reservation.Id, reservation.HeldUntil));
}

/// <summary>For the host, so that the first evening is not empty.</summary>
[Feature]
public static partial class ImportReservation
{
    public sealed partial record Command(GuestId Guest, GuestName Name, DateTimeOffset StartsAt, PartySize Party);

    static async Task<Decision<Reservation.Confirmed>> Handle(
        Command command, TableFinder finder, IJobScheduler jobs, TimeProvider clock, CancellationToken cancellationToken)
    {
        var (id, now) = (ReservationId.New(), clock.GetUtcNow());
        if ((await finder.Look(command.StartsAt.Evening(), cancellationToken)).Find(command.Party, command.StartsAt) is not { } slot)
        {
            return ReservationErrors.Full;
        }

        RemindGuest.Plan(jobs, id, command.StartsAt, now);
        return Reservation.Hold(id, command.Guest, command.Name, command.Party, slot, now + Seating.HoldFor).Then(held => held.Confirm(now));
    }
}

/// <summary>The guest, or someone who answers the phone. It serves every feature that loads one of these.</summary>
public sealed class OwnsReservation : IPolicy<object, Reservation.Held>, IPolicy<object, Reservation.Confirmed>
{
    public ValueTask<bool> Allows(ICurrentUser user, object message, Reservation.Held state, CancellationToken cancellationToken) =>
        new(Is(user, state.Guest));

    public ValueTask<bool> Allows(ICurrentUser user, object message, Reservation.Confirmed state, CancellationToken cancellationToken) =>
        new(Is(user, state.Guest));

    internal static bool Is(ICurrentUser user, GuestId? guest) => user.IsAuthenticated && (user.Id<GuestId>() == guest || Staff.Includes(user));
}

[Feature(Verb.Post, "/reservations/{id}/confirm"), Require<OwnsReservation>]
public static partial class ConfirmReservation
{
    public sealed partial record Command([Traced] ReservationId Id);

    static Decision<Reservation.Confirmed> Handle(Command command, [Load] Reservation.Held reservation, IJobScheduler jobs, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        RemindGuest.Plan(jobs, reservation.Id, reservation.StartsAt, now);
        return reservation.Confirm(now);
    }
}

/// <summary>
/// The version is the <c>ETag</c> of what the guest has seen. If someone has moved the visit since, for example on the phone, the answer is a
/// 412 and the guest looks again. A race for the table is something else, and starts over as in <see cref="BookTable"/>.
/// </summary>
[Feature(Verb.Put, "/reservations/{id}/time", RetryOnConflict = 3), Require<OwnsReservation>]
public static partial class MoveReservation
{
    public sealed partial record Command([Traced] ReservationId Id, DateTimeOffset StartsAt, long? Version);

    static IEnumerable<Violation> Validate(Command command, IOptions<OpeningHours> hours, TimeProvider clock) =>
        hours.Value.Check(command.StartsAt, clock.GetUtcNow());

    static async Task<Decision<Reservation.Confirmed>> Handle(
        Command command, [Load(IfMatch = nameof(Command.Version))] Reservation.Confirmed reservation, TableFinder finder, IJobScheduler jobs,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var evening = await finder.Look(command.StartsAt.Evening(), cancellationToken, reservation.Id);
        if (evening.Find(reservation.Party, command.StartsAt) is not { } slot)
        {
            return ReservationErrors.Full;
        }

        var now = clock.GetUtcNow();
        RemindGuest.Plan(jobs, reservation.Id, command.StartsAt, now);
        return reservation.Move(slot, now);
    }
}

/// <summary>Loads a reservation in any state, because a guest can change their mind before and after they have confirmed.</summary>
[Feature(Verb.Post, "/reservations/{id}/cancel")]
public static partial class CancelReservation
{
    public sealed partial record Command([Traced] ReservationId Id);

    static Decision<Reservation.Released> Handle(Command command, [Load] Reservation reservation, ICurrentUser user, IJobScheduler jobs)
    {
        RemindGuest.Cancel(jobs, reservation.Id);
        return reservation switch
        {
            Reservation.Held held when OwnsReservation.Is(user, held.Guest) => held.Cancel(),
            Reservation.Confirmed confirmed when OwnsReservation.Is(user, confirmed.Guest) => confirmed.Cancel(),
            Reservation.Held or Reservation.Confirmed => new Error.Forbidden(),
            Reservation.Seated or Reservation.Finished or Reservation.Released => ReservationErrors.NotPossible,
        };
    }
}

[Feature(Verb.Get, "/reservations/{id}")]
public static partial class GetReservation
{
    public sealed partial record Query(ReservationId Id);

    /// <param name="Version">Send it back as <c>If-Match</c> to move the visit.</param>
    public sealed record Response(
        ReservationId Id, string State, GuestName Name, PartySize Party, DateTimeOffset StartsAt, DateTimeOffset? HeldUntil, ReleaseReason? Reason,
        [ETag] long Version);

    static async Task<Result<Response>> Handle(Query query, ICurrentUser user, ReservationsDb.Reads reads, CancellationToken cancellationToken) =>
        await reads.Reservations.Where(row => row.Id == query.Id).VisibleTo(user)
            .Select(row => new Response(row.Id, row.State, row.Name, row.Party, row.StartsAt, row.HeldUntil, row.Reason, row.Version))
            .SingleOrDefaultAsync(cancellationToken) is { } reservation ? reservation : new Error.NotFound("reservation");
}

/// <summary>
/// The history of the workflow. It has an address of its own, because it goes on a moment after the reservation, and an <c>ETag</c> that is
/// the version of the reservation would not notice.
/// </summary>
[Feature(Verb.Get, "/reservations/{id}/steps")]
public static partial class GetSteps
{
    public sealed partial record Query(ReservationId Id);

    public sealed record Response(IReadOnlyList<Step> Steps);

    /// <param name="Cause">The event or deadline that led to the state.</param>
    public sealed record Step(string State, string? Cause, DateTimeOffset At);

    static async Task<Result<Response>> Handle(Query query, ICurrentUser user, ReservationsDb.Reads reads, CancellationToken cancellationToken) =>
        await reads.Reservations.Where(row => row.Id == query.Id).VisibleTo(user).AnyAsync(cancellationToken)
            ? new Response(await reads.AttendanceHistory.Where(step => step.WorkflowId == query.Id).OrderBy(step => step.Version)
                .Select(step => new Step(step.ToState, step.Trigger, step.At)).ToListAsync(cancellationToken))
            : new Error.NotFound("reservation");
}

[Feature(Verb.Get, "/reservations")]
public static partial class ListReservations
{
    public sealed partial record Query(Cursor? Cursor, int Size = 20);

    public sealed record Item(
        ReservationId Id, string State, PartySize Party, DateTimeOffset StartsAt, DateTimeOffset? HeldUntil, ReleaseReason? Reason, long Version);

    static Task<Result<Page<Item>>> Handle(Query query, ICurrentUser user, ReservationsDb.Reads reads, CancellationToken cancellationToken)
    {
        var me = user.Id<GuestId>();
        return reads.Reservations.Where(row => row.Guest == me).OrderByDescending(row => row.StartsAt).ToPage(
            query.Cursor,
            query.Size,
            row => new Item(row.Id, row.State, row.Party, row.StartsAt, row.HeldUntil, row.Reason, row.Version),
            cancellationToken: cancellationToken);
    }
}

internal static class ReservationRules
{
    public static IEnumerable<Violation> Check(this OpeningHours hours, DateTimeOffset startsAt, DateTimeOffset now) =>
        !hours.Times(startsAt.Evening()).Contains(startsAt)
            ? [new Violation("startsAt", $"Must be on the half hour, from {hours.Opens} to {hours.Closes.Add(-Seating.Visit)} UTC.")]
            : startsAt <= now ? [new Violation("startsAt", "Must not be over.")] : [];

    /// <summary>Those of other guests look like reservations that do not exist.</summary>
    public static IQueryable<ReservationRow> VisibleTo(this IQueryable<ReservationRow> reservations, ICurrentUser user)
    {
        GuestId? me = user.Id<GuestId>();
        return Staff.Includes(user) ? reservations : reservations.Where(row => row.Guest == me);
    }
}
