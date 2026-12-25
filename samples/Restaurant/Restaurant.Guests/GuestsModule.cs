using Microsoft.EntityFrameworkCore;
using Restaurant.Guests.Contracts;
using Restaurant.Guests.Domain;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Restaurant.Guests;

[Module("guests"), Require<SignedIn>]
public static partial class GuestsModule;

public sealed partial class GuestsDb(DbContextOptions<GuestsDb> options) : ModuleDbContext(options)
{
    protected override void OnRowsConfigured(ModelBuilder builder) => builder.Entity<MessageRow>().HasIndex(row => new { row.Guest, row.At });
}

[Service]
internal sealed class GuestLookup(GuestsDb.Reads reads) : IGuestLookup
{
    public Task<GuestItem?> Find(GuestId id, CancellationToken cancellationToken) => reads.Guests
        .Where(row => row.Id == id)
        .Select(row => new GuestItem(row.Name, row.State == nameof(Guest.Welcome)))
        .SingleOrDefaultAsync(cancellationToken);
}
