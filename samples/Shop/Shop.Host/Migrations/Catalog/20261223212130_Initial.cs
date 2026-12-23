using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Catalog;

/// <inheritdoc />
public partial class _20261223212130_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "catalog");

        migrationBuilder.CreateTable(
            name: "inbox",
            schema: "catalog",
            columns: table => new
            {
                event_id = table.Column<Guid>(type: "uuid", nullable: false),
                handler = table.Column<string>(type: "text", nullable: false),
                handled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox", x => new { x.event_id, x.handler });
            });

        migrationBuilder.CreateTable(
            name: "jobs",
            schema: "catalog",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                args = table.Column<string>(type: "text", nullable: true),
                name = table.Column<string>(type: "text", nullable: false),
                trace_parent = table.Column<string>(type: "character varying(55)", maxLength: 55, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                done_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                dead_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                failure = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_jobs", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "outbox",
            schema: "catalog",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                event_version = table.Column<int>(type: "integer", nullable: false),
                payload = table.Column<string>(type: "text", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                trace_parent = table.Column<string>(type: "character varying(55)", maxLength: 55, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                done_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                dead_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                failure = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_outbox", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "products",
            schema: "catalog",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                sku = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                category = table.Column<string>(type: "text", nullable: true),
                price = table.Column<decimal>(type: "numeric", nullable: true),
                stock = table.Column<int>(type: "integer", nullable: true),
                sold_out_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_products", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "product_reservations",
            schema: "catalog",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                parent_id = table.Column<Guid>(type: "uuid", nullable: false),
                position = table.Column<int>(type: "integer", nullable: false),
                order = table.Column<Guid>(type: "uuid", nullable: false),
                units = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_product_reservations", x => x.id);
                table.ForeignKey(
                    name: "FK_product_reservations_products_parent_id",
                    column: x => x.parent_id,
                    principalSchema: "catalog",
                    principalTable: "products",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_done_at_dead_at_due_at",
            schema: "catalog",
            table: "jobs",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_outbox_done_at_dead_at_due_at",
            schema: "catalog",
            table: "outbox",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_product_reservations_parent_id",
            schema: "catalog",
            table: "product_reservations",
            column: "parent_id");

        migrationBuilder.CreateIndex(
            name: "IX_products_sku",
            schema: "catalog",
            table: "products",
            column: "sku",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "inbox",
            schema: "catalog");

        migrationBuilder.DropTable(
            name: "jobs",
            schema: "catalog");

        migrationBuilder.DropTable(
            name: "outbox",
            schema: "catalog");

        migrationBuilder.DropTable(
            name: "product_reservations",
            schema: "catalog");

        migrationBuilder.DropTable(
            name: "products",
            schema: "catalog");
    }
}
