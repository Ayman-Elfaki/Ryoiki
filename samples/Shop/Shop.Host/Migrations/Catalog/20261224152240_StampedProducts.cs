using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Catalog;

/// <inheritdoc />
public partial class _20261224152240_StampedProducts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Nobody knows when the products that are already there were made.
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "created_at",
            schema: "catalog",
            table: "products",
            type: "timestamp with time zone",
            nullable: false,
            defaultValueSql: "now()");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "updated_at",
            schema: "catalog",
            table: "products",
            type: "timestamp with time zone",
            nullable: false,
            defaultValueSql: "now()");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "created_at",
            schema: "catalog",
            table: "products");

        migrationBuilder.DropColumn(
            name: "updated_at",
            schema: "catalog",
            table: "products");
    }
}
