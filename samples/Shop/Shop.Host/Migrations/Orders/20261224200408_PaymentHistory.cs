using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Orders;

/// <inheritdoc />
public partial class _20261224200408_PaymentHistory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ended_at",
            schema: "orders",
            table: "fulfilments",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "fulfilment_history",
            schema: "orders",
            columns: table => new
            {
                workflow_id = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                from_state = table.Column<string>(type: "text", nullable: true),
                to_state = table.Column<string>(type: "text", nullable: false),
                trigger = table.Column<string>(type: "text", nullable: true),
                at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_fulfilment_history", x => new { x.workflow_id, x.version });
                table.ForeignKey(
                    name: "FK_fulfilment_history_fulfilments_workflow_id",
                    column: x => x.workflow_id,
                    principalSchema: "orders",
                    principalTable: "fulfilments",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_fulfilments_state_ended_at",
            schema: "orders",
            table: "fulfilments",
            columns: new[] { "state", "ended_at" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "fulfilment_history",
            schema: "orders");

        migrationBuilder.DropIndex(
            name: "IX_fulfilments_state_ended_at",
            schema: "orders",
            table: "fulfilments");

        migrationBuilder.DropColumn(
            name: "ended_at",
            schema: "orders",
            table: "fulfilments");
    }
}
