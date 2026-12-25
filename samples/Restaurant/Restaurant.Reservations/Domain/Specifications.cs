using System.Linq.Expressions;
using Restaurant.Guests.Contracts;
using Ryoiki;

namespace Restaurant.Reservations.Domain;

[Specification]
public sealed partial record WaitingFor(DateOnly Evening)
{
    private Expression<Func<WaitlistEntry.Waiting, bool>> Criteria() => entry => entry.Evening == Evening;
}

[Specification]
public sealed partial record WaitingInVain(DateOnly Today)
{
    private Expression<Func<WaitlistEntry.Waiting, bool>> Criteria() => entry => entry.Evening < Today;
}

/// <summary>Someone else's place on the list looks like one that does not exist.</summary>
[Specification]
public sealed partial record WaitingAs(WaitlistEntryId Id, GuestId Guest)
{
    private Expression<Func<WaitlistEntry.Waiting, bool>> Criteria() => entry => entry.Id == Id && entry.Guest == Guest;
}

[Specification]
public sealed partial record SeatedBefore(DateTimeOffset Time)
{
    private Expression<Func<Reservation.Seated, bool>> Criteria() => reservation => reservation.StartsAt < Time;
}
