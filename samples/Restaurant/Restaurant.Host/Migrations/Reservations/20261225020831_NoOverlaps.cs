using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Restaurant.Host.Migrations.Reservations;

/// <summary>
/// Written by hand, because EF Core has no exclusion constraints. No two reservations have the same table (<c>=</c>) at times that overlap
/// (<c>&amp;&amp;</c>). A range does not include its end, so the next guests can come in the minute in which the others leave.
/// </summary>
public partial class _20261225020831_NoOverlaps : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Lets an index for ranges compare IDs as well.
        migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS btree_gist;");

        // Names the states that have a table. A condition such as <> 'Released' would let every state that is added later in as well, and a
        // range without a beginning and an end overlaps with every other one.
        migrationBuilder.Sql(
            """
            ALTER TABLE reservations.reservations ADD CONSTRAINT reservations_overlap
                EXCLUDE USING gist ("table" WITH =, tstzrange(starts_at, ends_at) WITH &&)
                WHERE (state IN ('Held', 'Confirmed', 'Seated'));
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("ALTER TABLE reservations.reservations DROP CONSTRAINT reservations_overlap;");
}
