using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Orders;

/// <summary>
/// Written by hand. The tool took <c>ship_to_street</c> for a new name of <c>ship_to</c>, which would have left the JSON in it.
/// </summary>
public partial class _20261225160102_AddressColumns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "ship_to_street", schema: "orders", table: "orders", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>(name: "ship_to_city", schema: "orders", table: "orders", type: "text", nullable: true);
        migrationBuilder.Sql(
            """
            UPDATE orders.orders SET ship_to_street = ship_to::json ->> 'Street', ship_to_city = ship_to::json ->> 'City'
            WHERE ship_to IS NOT NULL
            """);
        migrationBuilder.DropColumn(name: "ship_to", schema: "orders", table: "orders");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "ship_to", schema: "orders", table: "orders", type: "text", nullable: true);
        migrationBuilder.Sql(
            """
            UPDATE orders.orders SET ship_to = json_build_object('Street', ship_to_street, 'City', ship_to_city)::text
            WHERE ship_to_street IS NOT NULL
            """);
        migrationBuilder.DropColumn(name: "ship_to_street", schema: "orders", table: "orders");
        migrationBuilder.DropColumn(name: "ship_to_city", schema: "orders", table: "orders");
    }
}
