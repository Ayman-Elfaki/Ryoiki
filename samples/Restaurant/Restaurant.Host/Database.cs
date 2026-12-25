using Microsoft.EntityFrameworkCore;
using Restaurant.Floor;
using Restaurant.Floor.Contracts;
using Restaurant.Floor.Features;
using Restaurant.Guests;
using Restaurant.Guests.Contracts;
using Restaurant.Guests.Domain;
using Restaurant.Guests.Features;
using Restaurant.Reservations;
using Restaurant.Reservations.Features;
using Ryoiki;

namespace Restaurant.Host;

/// <summary>Creates the schemas and furnishes an empty restaurant. Can run again at any time.</summary>
public static class Database
{
    public static async Task Prepare(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FloorDb>().Database.MigrateAsync(cancellationToken);
        await scope.ServiceProvider.GetRequiredService<GuestsDb>().Database.MigrateAsync(cancellationToken);
        await scope.ServiceProvider.GetRequiredService<ReservationsDb>().Database.MigrateAsync(cancellationToken);
        if ((await scope.ServiceProvider.GetRequiredService<IFloorLookup>().Tables(cancellationToken)).Count > 0)
        {
            return;
        }

        // The same pipelines as those of the endpoints, only that nobody has to be signed in.
        var tables = scope.ServiceProvider.GetRequiredService<ImportTable.Handler>();
        foreach (var (label, seats) in new[] { ("Window 1", 2), ("Window 2", 2), ("Room 1", 4), ("Room 2", 4), ("Corner", 6) })
        {
            Check(await tables.Handle(new(Valid(TableLabel.Parse(label)), Size(seats)), cancellationToken));
        }

        var guests = scope.ServiceProvider.GetRequiredService<ImportGuest.Handler>();
        var known = new[] { ("Alice", 'a'), ("Bob", 'b'), ("Chloe", 'c'), ("Dan", 'd'), ("Emi", 'e') }
            .Select(guest => (Name: Valid(GuestName.Parse(guest.Item1)), Id: GuestId.From(Guid.Parse($"0199b000-0000-7000-8000-00000000000{guest.Item2}"))))
            .ToList();
        foreach (var (name, id) in known)
        {
            Check(await guests.Handle(new(id, name, Valid(Email.Parse($"{name.Value.ToLowerInvariant()}@example.com"))), cancellationToken));
        }

        // Tomorrow, because this evening may be over. Afterwards only the corner is free at seven.
        var reservations = scope.ServiceProvider.GetRequiredService<ImportReservation.Handler>();
        var tomorrow = DateOnly.FromDateTime(scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime).AddDays(1);
        var seven = new DateTimeOffset(tomorrow, new TimeOnly(19, 0), TimeSpan.Zero);
        foreach (var (guest, party) in new[] { (known[2], 2), (known[3], 2), (known[4], 4), (known[2], 3) })
        {
            Check(await reservations.Handle(new(guest.Id, guest.Name, seven, Size(party)), cancellationToken));
        }
    }

    private static PartySize Size(int people) => Valid(PartySize.Parse(people));

    private static void Check(Result<Success> result)
    {
        if (result.TryGetValue(out Error? error))
        {
            throw new InvalidOperationException($"The restaurant could not be furnished. {error}");
        }
    }

    private static T Valid<T>(Result<T> result) where T : notnull => result switch
    {
        T value => value,
        Error error => throw new InvalidOperationException(error.ToString()),
    };
}
