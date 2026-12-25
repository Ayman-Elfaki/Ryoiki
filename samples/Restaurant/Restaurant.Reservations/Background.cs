using Microsoft.EntityFrameworkCore;
using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Restaurant.Reservations.Contracts;
using Restaurant.Reservations.Domain;
using Ryoiki;

namespace Restaurant.Reservations;

/// <summary>The guest did not confirm in time.</summary>
[Event("reservations.hold-expired", Key = nameof(ReservationId))]
public sealed partial record HoldExpired(ReservationId ReservationId);

/// <summary>The guest should be here by now.</summary>
[Event("reservations.arrival-overdue", Key = nameof(ReservationId))]
public sealed partial record ArrivalOverdue(ReservationId ReservationId);

/// <summary>Their table is still occupied, so the guests get more time.</summary>
[Event("reservations.kept-waiting", Key = nameof(ReservationId))]
public sealed partial record GuestKeptWaiting(ReservationId ReservationId, DateTimeOffset Until);

/// <summary>
/// Waits for the guest: first to confirm, then to come. It only knows about time. When a deadline is over it says so and stays where it is,
/// because the reservation decides what that means, and the guest may have been faster. What the reservation says then ends it.
/// </summary>
[Workflow(History = true, KeepEnded = "30.00:00:00")]
public closed partial record Attendance(ReservationId Id)
{
    [On]
    public static Decision<Holding> Begin(ReservationHeld held) => new Holding(held.ReservationId, held.HeldUntil);

    public sealed partial record Holding(ReservationId Id, DateTimeOffset? HeldUntil) : Attendance(Id)
    {
        [On(At = nameof(HeldUntil))]
        public Decision<Holding> Expire() => (this with { HeldUntil = null }).Raise(new HoldExpired(Id));

        [On(IfMissing = Otherwise.Fail)]
        public Decision<Expecting> Confirm(ReservationConfirmed confirmed) => new Expecting(Id, confirmed.StartsAt + Seating.Grace);

        [On(IfMissing = Otherwise.Fail)]
        public Decision<Over> End(ReservationReleased released) => new Over(Id);
    }

    public sealed partial record Expecting(ReservationId Id, DateTimeOffset? GiveUpAt) : Attendance(Id)
    {
        /// <summary>Another time means another deadline. The old one never comes.</summary>
        [On(IfMissing = Otherwise.Fail)]
        public Decision<Expecting> Move(ReservationMoved moved) => this with { GiveUpAt = moved.StartsAt + Seating.Grace };

        [On(IfMissing = Otherwise.Fail)]
        public Decision<Expecting> Wait(GuestKeptWaiting kept) => this with { GiveUpAt = kept.Until };

        [On(At = nameof(GiveUpAt))]
        public Decision<Expecting> GiveUp() => (this with { GiveUpAt = null }).Raise(new ArrivalOverdue(Id));

        [On(IfMissing = Otherwise.Fail)]
        public Decision<Over> Arrive(PartySeated seated) => new Over(Id);

        [On(IfMissing = Otherwise.Fail)]
        public Decision<Over> End(ReservationReleased released) => new Over(Id);
    }

    public sealed partial record Over(ReservationId Id) : Attendance(Id);
}

/// <summary>
/// Loads the reservation in any state. <c>[Load] Reservation.Held</c> would be a conflict if the guest has just confirmed, which is tried again
/// and again and ends as dead work, although everything is fine. So that is an error of its own here, and a rule says to skip it.
/// </summary>
[On]
[OnError(ReservationErrors.MovedOnCode, Reaction.Skip)]
public static partial class LapseHold
{
    static Decision<Reservation.Released> Handle(HoldExpired expired, [Load] Reservation reservation) =>
        reservation is Reservation.Held held ? held.Lapse() : ReservationErrors.MovedOn;
}

/// <summary>Guests who are here but cannot sit down, because others are still at their table, have not missed anything.</summary>
[On]
[OnError(ReservationErrors.MovedOnCode, Reaction.Skip)]
public static partial class MissVisit
{
    static async Task<Decision<Reservation>> Handle(
        ArrivalOverdue overdue, [Load] Reservation reservation, ReservationsDb.Reads reads, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (reservation is not Reservation.Confirmed confirmed)
        {
            return ReservationErrors.MovedOn;
        }

        var now = clock.GetUtcNow();
        return await reads.Reservations.AnyAsync(row => row.Table == confirmed.Table && row.State == nameof(Reservation.Seated), cancellationToken)
            ? confirmed.KeepWaiting(now).As<Reservation>()
            : confirmed.Miss(now).As<Reservation>();
    }
}

/// <summary>
/// A day before the visit. Only the reminder that was queued last counts (<c>Unique</c>), so a visit that is moved simply gets a new one. To
/// move the old one with <c>Reschedule</c> would not be enough: if it has already run, there is nothing left to move.
/// </summary>
[Job("remind-guest", Key = nameof(Args.Reservation), Unique = true)]
[OnError(ReservationErrors.MovedOnCode, Reaction.Skip)]
public static partial class RemindGuest
{
    public sealed record Args(ReservationId Reservation);

    internal static void Plan(IJobScheduler jobs, ReservationId reservation, DateTimeOffset startsAt, DateTimeOffset now)
    {
        // Whoever has just chosen a time that is less than a day away needs no reminder.
        if (startsAt - Seating.RemindBefore is var due && due > now)
        {
            Enqueue(jobs, new Args(reservation), due);
        }
        else
        {
            Cancel(jobs, reservation);
        }
    }

    static Decision<Reservation.Confirmed> Handle(Args args, [Load] Reservation reservation) =>
        reservation is Reservation.Confirmed confirmed ? confirmed.Remind() : ReservationErrors.MovedOn;
}

[On]
public static partial class OfferFreedTable
{
    static void Handle(TableFreed freed, IJobScheduler jobs, TimeProvider clock) =>
        OfferTables.Enqueue(jobs, new OfferTables.Args(freed.Evening), clock.GetUtcNow());
}

[On]
public static partial class OfferOpenedTable
{
    static async Task Handle(
        TableOpened opened, ReservationsDb.Reads reads, IJobScheduler jobs, TimeProvider clock, CancellationToken cancellationToken)
    {
        var evenings = await reads.WaitlistEntries.Where(row => row.State == nameof(WaitlistEntry.Waiting))
            .Select(row => row.Evening).Distinct().ToListAsync(cancellationToken);
        foreach (var evening in evenings)
        {
            OfferTables.Enqueue(jobs, new OfferTables.Args(evening), clock.GetUtcNow());
        }
    }
}

/// <summary>
/// Gives a free table to whoever has waited longest and fits. The entry and the new reservation are one commit, so nobody loses their place
/// without getting a table. Then it runs again for the next one, until nobody fits any more.
/// </summary>
[Job("offer-tables", Key = nameof(Args.Day), Unique = true)]
[OnError("waitlist.nobody_fits", Reaction.Skip)]
public static partial class OfferTables
{
    private static readonly DomainError NobodyFits = new("waitlist.nobody_fits", "Nobody on the list fits.");

    public sealed record Args(DateOnly Evening)
    {
        /// <summary>A date cannot be a key, but a text can.</summary>
        public string Day => $"{Evening:yyyy-MM-dd}";
    }

    static async Task<(Decision<WaitlistEntry.Offered>, Decision<Reservation.Held>)> Handle(
        Args args, [Load<WaitingFor>(Max = 100)] IReadOnlyList<WaitlistEntry.Waiting> waiting, TableFinder finder, IJobScheduler jobs, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var evening = await finder.Look(args.Evening, cancellationToken);
        var fitting =
            from entry in waiting
            from time in evening.Times
            where entry.From <= time && time <= entry.Until
            let slot = evening.Find(entry.Party, time)
            where slot is not null
            select (entry, slot);
        if (fitting.FirstOrDefault() is not ({ } next, { } free))
        {
            return (NobodyFits, NobodyFits);
        }

        var (id, now) = (ReservationId.New(), clock.GetUtcNow());
        Enqueue(jobs, args, now);
        return (next.Offer(id), Reservation.Hold(id, next.Guest, next.Name, next.Party, free, now + Seating.OfferFor, fromWaitlist: true));
    }
}

/// <summary>Everyone who was promised this table needs another one. Whoever already sits there may stay.</summary>
[On]
public static partial class ClearClosedTable
{
    static async Task Handle(
        TableClosed closed, ReservationsDb.Reads reads, IJobScheduler jobs, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var promised = await reads.Reservations
            .Where(row => row.Table == closed.TableId && row.EndsAt > now
                && (row.State == nameof(Reservation.Held) || row.State == nameof(Reservation.Confirmed)))
            .Select(row => new { row.Id, Guest = row.Guest!.Value, row.StartsAt }).ToListAsync(cancellationToken);
        foreach (var visit in promised)
        {
            FindAnotherTable.Enqueue(jobs, new FindAnotherTable.Args(visit.Id, closed.TableId, visit.Guest, visit.StartsAt), now);
        }
    }
}

/// <summary>
/// The table can be closed while someone reserves it. Nothing commits in two modules at once, so either <see cref="ClearClosedTable"/> finds
/// the reservation, or it was saved later, and then the table is closed by the time this looks.
/// </summary>
[On]
public static partial class CheckAssignedTable
{
    static async Task Handle(
        TableAssigned assigned, IFloorLookup floor, ReservationsDb.Reads reads, IJobScheduler jobs, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if ((await floor.Tables(cancellationToken)).Any(table => table.Id == assigned.Table && table.IsInService))
        {
            return;
        }

        var visit = await reads.Reservations.Where(row => row.Id == assigned.ReservationId)
            .Select(row => new { Guest = row.Guest!.Value, row.StartsAt }).SingleAsync(cancellationToken);
        FindAnotherTable.Enqueue(
            jobs, new FindAnotherTable.Args(assigned.ReservationId, assigned.Table, visit.Guest, visit.StartsAt), clock.GetUtcNow());
    }
}

/// <summary>
/// If all others are taken it is tried again for a while, because someone may cancel. When it is given up, the guest hears of it.
/// </summary>
[Job("find-another-table", Key = nameof(Args.Reservation))]
[OnError(ReservationErrors.MovedOnCode, Reaction.Skip)]
public static partial class FindAnotherTable
{
    public sealed record Args(ReservationId Reservation, TableId From, GuestId Guest, DateTimeOffset StartsAt);

    static async Task<Decision<Reservation>> Handle(
        Args args, [Load] Reservation reservation, TableFinder finder, CancellationToken cancellationToken)
    {
        return reservation switch
        {
            Reservation.Held held when held.Table == args.From =>
                await Find(held.Party, held.StartsAt) is { } slot ? held.Take(slot).As<Reservation>() : ReservationErrors.Full,
            Reservation.Confirmed confirmed when confirmed.Table == args.From =>
                await Find(confirmed.Party, confirmed.StartsAt) is { } slot ? confirmed.Take(slot).As<Reservation>() : ReservationErrors.Full,
            _ => ReservationErrors.MovedOn,
        };

        async Task<Slot?> Find(PartySize party, DateTimeOffset startsAt) =>
            (await finder.Look(startsAt.Evening(), cancellationToken, args.Reservation)).Find(party, startsAt);
    }

    static NoTableLeft GaveUp(Args args) => new(args.Reservation, args.Guest, args.StartsAt);
}

/// <summary>Nobody waits for an evening that is over.</summary>
[Job("close-waitlist", Cron = "0 4 * * *")]
public static partial class CloseWaitlist
{
    static WaitingInVain Old(TimeProvider clock) => new(clock.GetUtcNow().Evening());

    static IEnumerable<Decision<WaitlistEntry.Passed>> Handle([Load<WaitingInVain>(Max = 500)] IReadOnlyList<WaitlistEntry.Waiting> entries) =>
        entries.Select(entry => entry.Pass());
}

/// <summary>Someone always forgets to say that the last guests have left, and their tables would be occupied the next evening.</summary>
[Job("clear-tables", Cron = "0 4 * * *")]
public static partial class ClearTables
{
    static SeatedBefore Yesterday(TimeProvider clock) => new(new(clock.GetUtcNow().Evening(), TimeOnly.MinValue, TimeSpan.Zero));

    static IEnumerable<Decision<Reservation.Finished>> Handle(
        [Load<SeatedBefore>(Max = 500)] IReadOnlyList<Reservation.Seated> forgotten, TimeProvider clock) =>
        forgotten.Select(reservation => reservation.Finish(clock.GetUtcNow()));
}
