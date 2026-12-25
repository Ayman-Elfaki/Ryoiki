using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Ryoiki;

namespace Restaurant.Reservations.Contracts;

[Id]
public readonly partial record struct ReservationId;

public enum ReleaseReason
{
    Cancelled,

    /// <summary>The guest did not confirm in time.</summary>
    Lapsed,

    /// <summary>The guest did not come.</summary>
    Missed,
}

// All of them have the same Key, so the events of one reservation are handled in their order.

/// <summary>A table is set aside for a short time. The guest has to confirm, or it goes to someone else.</summary>
[Event("reservations.held", Key = nameof(ReservationId))]
public sealed partial record ReservationHeld(
    [Traced] ReservationId ReservationId, GuestId Guest, PartySize Party, DateTimeOffset StartsAt, DateTimeOffset HeldUntil, bool FromWaitlist);

[Event("reservations.confirmed", Key = nameof(ReservationId))]
public sealed partial record ReservationConfirmed([Traced] ReservationId ReservationId, GuestId Guest, PartySize Party, DateTimeOffset StartsAt);

[Event("reservations.moved", Key = nameof(ReservationId))]
public sealed partial record ReservationMoved([Traced] ReservationId ReservationId, GuestId Guest, PartySize Party, DateTimeOffset StartsAt);

[Event("reservations.near", Key = nameof(ReservationId))]
public sealed partial record VisitIsNear([Traced] ReservationId ReservationId, GuestId Guest, PartySize Party, DateTimeOffset StartsAt);

/// <summary>The guests are here. Those without a reservation raise nothing, because nobody was waiting for them.</summary>
[Event("reservations.seated", Key = nameof(ReservationId))]
public sealed partial record PartySeated([Traced] ReservationId ReservationId);

[Event("reservations.released", Key = nameof(ReservationId))]
public sealed partial record ReservationReleased([Traced] ReservationId ReservationId, GuestId Guest, DateTimeOffset StartsAt, ReleaseReason Reason);

/// <summary>Its table was closed and there is no other one.</summary>
[Event("reservations.homeless", Key = nameof(ReservationId))]
public sealed partial record NoTableLeft([Traced] ReservationId ReservationId, GuestId Guest, DateTimeOffset StartsAt);
