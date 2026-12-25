using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Restaurant.Reservations.Contracts;
using Ryoiki;

namespace Restaurant.Reservations.Domain;

/// <summary>Its ID begins with the time, so the order of the IDs is that in which the guests came.</summary>
[Id]
public readonly partial record struct WaitlistEntryId;

/// <summary>Someone who would come on a full evening, if a table became free.</summary>
[Aggregate]
public closed partial record WaitlistEntry(WaitlistEntryId Id)
{
    /// <param name="from">The earliest time at which the visit can begin.</param>
    /// <param name="until">The latest.</param>
    public static Decision<Waiting> Join(
        WaitlistEntryId id, GuestId guest, GuestName name, PartySize party, DateOnly evening, DateTimeOffset from, DateTimeOffset until) =>
        new Waiting(id, guest, name, party, evening, from, until);

    public sealed partial record Waiting(
        WaitlistEntryId Id, GuestId Guest, GuestName Name, PartySize Party, DateOnly Evening, DateTimeOffset From, DateTimeOffset Until)
        : WaitlistEntry(Id)
    {
        public Decision<Offered> Offer(ReservationId reservation) => new Offered(Id, Guest, Party, Evening, reservation);

        public Decision<Left> Leave() => new Left(Id, Guest, Party, Evening);

        public Decision<Passed> Pass() => new Passed(Id, Guest, Party, Evening);
    }

    /// <summary>
    /// The end, also if the guest does not confirm. Back on the list they would be the first again, and be offered the same table forever.
    /// </summary>
    public sealed partial record Offered(WaitlistEntryId Id, GuestId Guest, PartySize Party, DateOnly Evening, ReservationId Reservation)
        : WaitlistEntry(Id);

    public sealed partial record Left(WaitlistEntryId Id, GuestId Guest, PartySize Party, DateOnly Evening) : WaitlistEntry(Id);

    /// <summary>The evening is over, and nothing became free.</summary>
    public sealed partial record Passed(WaitlistEntryId Id, GuestId Guest, PartySize Party, DateOnly Evening) : WaitlistEntry(Id);
}
