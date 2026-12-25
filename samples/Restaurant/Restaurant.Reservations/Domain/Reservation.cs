using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Restaurant.Reservations.Contracts;
using Ryoiki;

namespace Restaurant.Reservations.Domain;

public static class ReservationErrors
{
    public static readonly DomainError Full = new("restaurant.full", "No table is free at that time.");

    public static readonly DomainError TableTaken = new("table.taken", "This table is taken, or will be before the visit is over.");

    public static readonly DomainError TableUnfit = new("table.unfit", "This table is too small or out of service.");

    public static readonly DomainError TooLateToConfirm = new("reservation.hold_over", "The table was only held for a short time, which is over.");

    public static readonly DomainError TooLateToChange = new("reservation.begun", "The visit has already begun.");

    public static readonly DomainError TooEarly = new("reservation.too_early", "The table is not ready that long before the visit.");

    public static readonly DomainError NotPossible = new("reservation.over", "This reservation is over, or the guests are already here.");

    public static readonly DomainError UnknownGuest = new("guest.unknown", "Say who you are first.");

    public static readonly DomainError Barred = new("guest.barred", "You have missed too many visits. Please call us.");

    /// <summary>For work that comes too late to matter, because someone was faster. Whoever returns it is skipped.</summary>
    public static readonly DomainError MovedOn = new(MovedOnCode, "The reservation has moved on.");

    public const string MovedOnCode = "reservation.moved_on";
}

/// <summary>A table can be free again. Whoever waits for that evening may get it.</summary>
[Event("reservations.table-freed")]
public sealed partial record TableFreed(DateOnly Evening);

/// <summary>Someone was promised this table, which may have been closed in the same moment.</summary>
[Event("reservations.table-assigned", Key = nameof(ReservationId))]
public sealed partial record TableAssigned(ReservationId ReservationId, TableId Table);

/// <summary>
/// Everyone who has a table, or had one. Held, Confirmed and Seated ones occupy it, and the database makes sure that no two of them do so at
/// the same time (see <see cref="ReservationsDb"/>). For that <c>StartsAt</c> and <c>EndsAt</c> are properties of the states: a record of
/// both would be JSON, and a computed end would be no column at all.
/// </summary>
[Aggregate]
public closed partial record Reservation(ReservationId Id)
{
    public static Decision<Held> Hold(
        ReservationId id, GuestId guest, GuestName name, PartySize party, Slot slot, DateTimeOffset until, bool fromWaitlist = false)
    {
        // Nobody has to confirm after the visit has begun.
        var heldUntil = until < slot.StartsAt ? until : slot.StartsAt;
        return new Held(id, guest, name, party, slot.Table, slot.StartsAt, slot.EndsAt, heldUntil)
            .Raise(new ReservationHeld(id, guest, party, slot.StartsAt, heldUntil, fromWaitlist))
            .Raise(new TableAssigned(id, slot.Table));
    }

    /// <summary>Guests without a reservation. They are here already, and take a table like any others.</summary>
    public static Decision<Seated> WalkIn(ReservationId id, GuestName name, PartySize party, Slot slot) =>
        new Seated(id, null, name, party, slot.Table, slot.StartsAt, slot.EndsAt, slot.StartsAt);

    public sealed partial record Held(
        ReservationId Id, GuestId Guest, GuestName Name, PartySize Party, TableId Table, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
        DateTimeOffset HeldUntil) : Reservation(Id)
    {
        /// <summary>Asks the clock itself, because the job that ends the hold can be late.</summary>
        public Decision<Confirmed> Confirm(DateTimeOffset at) => at < HeldUntil
            ? new Confirmed(Id, Guest, Name, Party, Table, StartsAt, EndsAt, false).Raise(new ReservationConfirmed(Id, Guest, Party, StartsAt))
            : ReservationErrors.TooLateToConfirm;

        public Decision<Held> Take(Slot slot) =>
            (this with { Table = slot.Table }).Raise(new TableAssigned(Id, slot.Table));

        public Decision<Released> Cancel() => Release(ReleaseReason.Cancelled);

        public Decision<Released> Lapse() => Release(ReleaseReason.Lapsed);

        private Decision<Released> Release(ReleaseReason reason) => new Released(Id, Guest, Name, Party, StartsAt, reason)
            .Raise(new ReservationReleased(Id, Guest, StartsAt, reason))
            .Raise(new TableFreed(StartsAt.Evening()));
    }

    public sealed partial record Confirmed(
        ReservationId Id, GuestId Guest, GuestName Name, PartySize Party, TableId Table, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
        bool Reminded) : Reservation(Id)
    {
        public Decision<Confirmed> Move(Slot slot, DateTimeOffset at) => at >= StartsAt
            ? ReservationErrors.TooLateToChange
            : (this with { Table = slot.Table, StartsAt = slot.StartsAt, EndsAt = slot.EndsAt, Reminded = false })
                .Raise(new ReservationMoved(Id, Guest, Party, slot.StartsAt))
                .Raise(new TableAssigned(Id, slot.Table))
                .Raise(new TableFreed(StartsAt.Evening()));

        /// <summary>Another table at the same time, which is nothing that the guest has to know.</summary>
        public Decision<Confirmed> Take(Slot slot) =>
            (this with { Table = slot.Table }).Raise(new TableAssigned(Id, slot.Table));

        public Decision<Confirmed> Remind() => Reminded
            ? ReservationErrors.MovedOn
            : (this with { Reminded = true }).Raise(new VisitIsNear(Id, Guest, Party, StartsAt));

        /// <summary>A little early is fine. Whether the guests before them have left is something that only the database knows.</summary>
        public Decision<Seated> Seat(DateTimeOffset at) => at < StartsAt - Seating.Step
            ? ReservationErrors.TooEarly
            : new Seated(Id, Guest, Name, Party, Table, StartsAt, EndsAt, at).Raise(new PartySeated(Id));

        public Decision<Released> Cancel() => Release(ReleaseReason.Cancelled);

        /// <summary>The visit may have been moved since someone began to wait for the guests.</summary>
        public Decision<Released> Miss(DateTimeOffset at) =>
            at < StartsAt + Seating.Grace ? ReservationErrors.MovedOn : Release(ReleaseReason.Missed);

        /// <summary>Those before them have not left, so nobody can tell yet whether these guests have come.</summary>
        public Decision<Confirmed> KeepWaiting(DateTimeOffset at) =>
            at < StartsAt + Seating.Grace ? ReservationErrors.MovedOn : this.Raise(new GuestKeptWaiting(Id, at + Seating.Grace));

        private Decision<Released> Release(ReleaseReason reason) => new Released(Id, Guest, Name, Party, StartsAt, reason)
            .Raise(new ReservationReleased(Id, Guest, StartsAt, reason))
            .Raise(new TableFreed(StartsAt.Evening()));
    }

    /// <param name="Guest">Null for those who came without a reservation.</param>
    public sealed partial record Seated(
        ReservationId Id, GuestId? Guest, GuestName Name, PartySize Party, TableId Table, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
        DateTimeOffset SeatedAt) : Reservation(Id)
    {
        public Decision<Finished> Finish(DateTimeOffset at) =>
            new Finished(Id, Guest, Name, Party, Table, StartsAt, EndsAt, SeatedAt, at).Raise(new TableFreed(StartsAt.Evening()));
    }

    public sealed partial record Finished(
        ReservationId Id, GuestId? Guest, GuestName Name, PartySize Party, TableId Table, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
        DateTimeOffset SeatedAt, DateTimeOffset LeftAt) : Reservation(Id);

    /// <summary>Has no table any more.</summary>
    public sealed partial record Released(
        ReservationId Id, GuestId Guest, GuestName Name, PartySize Party, DateTimeOffset StartsAt, ReleaseReason Reason) : Reservation(Id);
}
