using Microsoft.EntityFrameworkCore;
using Restaurant.Floor.Contracts;
using Restaurant.Guests.Contracts;
using Restaurant.Reservations.Contracts;
using Restaurant.Reservations.Domain;
using Ryoiki;

namespace Restaurant.Reservations.Features;

/// <summary>
/// Looks for a table at once, because one may have become free since the guest looked. An answer that says "full" would be too old for that.
/// </summary>
[Feature(Verb.Post, "/waitlist")]
public static partial class JoinWaitlist
{
    /// <param name="From">The earliest time at which they would come.</param>
    /// <param name="Until">The latest.</param>
    public sealed partial record Command(DateOnly Evening, PartySize Party, TimeOnly From, TimeOnly Until);

    public sealed record Response(WaitlistEntryId Id);

    static IEnumerable<Violation> Validate(Command command, TimeProvider clock)
    {
        if (command.From > command.Until)
        {
            yield return new Violation("until", "Must not be before the earliest time.");
        }

        if (command.Evening < clock.GetUtcNow().Evening())
        {
            yield return new Violation("evening", "Must not be over.");
        }
    }

    static async Task<Decision<WaitlistEntry.Waiting>> Handle(
        Command command, ICurrentUser user, IGuestLookup guests, IJobScheduler jobs, TimeProvider clock, CancellationToken cancellationToken)
    {
        var id = user.Id<GuestId>();
        OfferTables.Enqueue(jobs, new OfferTables.Args(command.Evening), clock.GetUtcNow());
        return await guests.Find(id, cancellationToken) switch
        {
            null => ReservationErrors.UnknownGuest,
            { IsWelcome: false } => ReservationErrors.Barred,
            var guest => WaitlistEntry.Join(
                WaitlistEntryId.New(), id, guest.Name, command.Party, command.Evening,
                new(command.Evening, command.From, TimeSpan.Zero), new(command.Evening, command.Until, TimeSpan.Zero)),
        };
    }

    static Response Respond(WaitlistEntry.Waiting entry) => new(entry.Id);
}

[Feature(Verb.Delete, "/waitlist/{id}")]
public static partial class LeaveWaitlist
{
    public sealed partial record Command(WaitlistEntryId Id);

    static WaitingAs Mine(Command command, ICurrentUser user) => new(command.Id, user.Id<GuestId>());

    static Decision<WaitlistEntry.Left> Handle(Command command, [Load<WaitingAs>] WaitlistEntry.Waiting entry) => entry.Leave();
}

/// <summary>Where the guest still waits, and what became of the rest.</summary>
[Feature(Verb.Get, "/waitlist")]
public static partial class ListWaitlist
{
    private const int Shown = 20;

    public sealed record Response(IReadOnlyList<Item> Entries);

    public sealed record Item(
        WaitlistEntryId Id, string State, DateOnly Evening, PartySize Party, DateTimeOffset? From, DateTimeOffset? Until, ReservationId? Reservation);

    static async Task<Response> Handle(ICurrentUser user, ReservationsDb.Reads reads, CancellationToken cancellationToken)
    {
        var me = user.Id<GuestId>();
        return new(await reads.WaitlistEntries.Where(row => row.Guest == me).OrderByDescending(row => row.Id).Take(Shown)
            .Select(row => new Item(row.Id, row.State, row.Evening, row.Party, row.From, row.Until, row.Reservation))
            .ToListAsync(cancellationToken));
    }
}
