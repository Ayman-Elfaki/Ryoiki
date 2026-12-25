using Microsoft.EntityFrameworkCore;
using Restaurant.Floor.Contracts;
using Restaurant.Floor.Domain;
using Restaurant.Guests.Contracts;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Restaurant.Floor;

/// <summary>Only the staff has any business here.</summary>
[Module("floor"), Require<Staff>]
public static partial class FloorModule;

public sealed partial class FloorDb(DbContextOptions<FloorDb> options) : ModuleDbContext(options)
{
    protected override void OnRowsConfigured(ModelBuilder builder) =>
        builder.Entity<TableRow>().HasIndex(row => row.Label).IsUnique()
            .HasConflict("table.label_taken", "Another table has this label.");
}

[Service]
internal sealed class FloorLookup(FloorDb.Reads reads) : IFloorLookup
{
    public async Task<IReadOnlyList<TableItem>> Tables(CancellationToken cancellationToken) => await reads.Tables
        .OrderBy(row => row.Seats).ThenBy(row => row.Label)
        .Select(row => new TableItem(row.Id, row.Label, row.Seats, row.State == nameof(Table.InService)))
        .ToListAsync(cancellationToken);
}
