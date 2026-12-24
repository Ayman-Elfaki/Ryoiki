using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Billing;

/// <inheritdoc />
public partial class _20261224185042_KeyedEvents : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_outbox_name_key",
            schema: "billing",
            table: "outbox");

        migrationBuilder.CreateIndex(
            name: "IX_outbox_key",
            schema: "billing",
            table: "outbox",
            column: "key");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_outbox_key",
            schema: "billing",
            table: "outbox");

        migrationBuilder.CreateIndex(
            name: "IX_outbox_name_key",
            schema: "billing",
            table: "outbox",
            columns: new[] { "name", "key" });
    }
}
