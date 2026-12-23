using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Orders;

/// <inheritdoc />
public partial class _20261223175632_QueueUpkeep : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_outbox_due_at",
            schema: "orders",
            table: "outbox");

        migrationBuilder.DropIndex(
            name: "IX_jobs_due_at",
            schema: "orders",
            table: "jobs");

        migrationBuilder.AddColumn<string>(
            name: "trace_parent",
            schema: "orders",
            table: "outbox",
            type: "character varying(55)",
            maxLength: 55,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "trace_parent",
            schema: "orders",
            table: "jobs",
            type: "character varying(55)",
            maxLength: 55,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_outbox_done_at_dead_at_due_at",
            schema: "orders",
            table: "outbox",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_done_at_dead_at_due_at",
            schema: "orders",
            table: "jobs",
            columns: new[] { "done_at", "dead_at", "due_at" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_outbox_done_at_dead_at_due_at",
            schema: "orders",
            table: "outbox");

        migrationBuilder.DropIndex(
            name: "IX_jobs_done_at_dead_at_due_at",
            schema: "orders",
            table: "jobs");

        migrationBuilder.DropColumn(
            name: "trace_parent",
            schema: "orders",
            table: "outbox");

        migrationBuilder.DropColumn(
            name: "trace_parent",
            schema: "orders",
            table: "jobs");

        migrationBuilder.CreateIndex(
            name: "IX_outbox_due_at",
            schema: "orders",
            table: "outbox",
            column: "due_at");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_due_at",
            schema: "orders",
            table: "jobs",
            column: "due_at");
    }
}
