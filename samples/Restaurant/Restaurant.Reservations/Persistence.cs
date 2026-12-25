using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Restaurant.Reservations.Domain;
using Ryoiki.EntityFrameworkCore;

namespace Restaurant.Reservations;

// Ryoiki finds these classes and applies them after the mapping that it has generated.

/// <summary>
/// "Nobody else has this table at that time" is not something that one reservation can know. The database can, with two constraints.
/// <para>
/// <c>reservations_overlap</c> keeps visits from overlapping. EF Core does not know this kind, so it is in the migration <c>NoOverlaps</c>. It
/// has no error of its own on purpose: <c>RetryOnConflict</c> starts over after a conflict without a name. So whoever loses a race for a table
/// looks again and gets another one, and only hears that the restaurant is full if it is.
/// </para>
/// <para>
/// The unique index below is about people instead of plans. Guests who stay too long still sit there, although their time is over.
/// </para>
/// </summary>
internal sealed class ReservationConfiguration : IEntityTypeConfiguration<ReservationRow>
{
    public void Configure(EntityTypeBuilder<ReservationRow> reservation)
    {
        reservation.HasIndex(row => row.Table).IsUnique().HasFilter($"state = '{nameof(Reservation.Seated)}'")
            .HasConflict("table.occupied", "Other guests still sit there.");
        reservation.HasIndex(row => row.StartsAt);
        reservation.HasIndex(row => row.Guest);
    }
}

internal sealed class WaitlistEntryConfiguration : IEntityTypeConfiguration<WaitlistEntryRow>
{
    public void Configure(EntityTypeBuilder<WaitlistEntryRow> entry) =>
        entry.HasIndex(row => new { row.Guest, row.Evening }).IsUnique()
            .HasFilter($"state = '{nameof(WaitlistEntry.Waiting)}'")
            .HasConflict("waitlist.joined", "You are already on the list for this evening.");
}
