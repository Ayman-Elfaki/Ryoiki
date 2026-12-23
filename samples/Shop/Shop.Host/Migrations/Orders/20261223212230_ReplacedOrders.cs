using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Orders;

/// <inheritdoc />
public partial class _20261223212230_ReplacedOrders : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "by",
            schema: "orders",
            table: "fulfilments",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_orders_customer",
            schema: "orders",
            table: "orders",
            column: "customer");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_orders_customer",
            schema: "orders",
            table: "orders");

        migrationBuilder.DropColumn(
            name: "by",
            schema: "orders",
            table: "fulfilments");
    }
}
