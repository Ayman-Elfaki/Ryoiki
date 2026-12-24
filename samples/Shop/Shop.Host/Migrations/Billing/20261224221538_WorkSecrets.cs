using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Billing;

/// <inheritdoc />
public partial class _20261224221538_WorkSecrets : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "secret",
            schema: "billing",
            table: "outbox",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "secret",
            schema: "billing",
            table: "jobs",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "secret",
            schema: "billing",
            table: "outbox");

        migrationBuilder.DropColumn(
            name: "secret",
            schema: "billing",
            table: "jobs");
    }
}
