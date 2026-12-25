using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Restaurant.Host.Migrations.Floor;

/// <inheritdoc />
public partial class _20261225020809_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "floor");

        migrationBuilder.CreateTable(
            name: "inbox",
            schema: "floor",
            columns: table => new
            {
                event_id = table.Column<Guid>(type: "uuid", nullable: false),
                handler = table.Column<string>(type: "text", nullable: false),
                handled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                reason = table.Column<string>(type: "text", nullable: true),
                failure_kind = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox", x => new { x.event_id, x.handler });
            });

        migrationBuilder.CreateTable(
            name: "jobs",
            schema: "floor",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                args = table.Column<string>(type: "text", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                name = table.Column<string>(type: "text", nullable: false),
                trace_parent = table.Column<string>(type: "character varying(55)", maxLength: 55, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                done_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                dead_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                failure = table.Column<string>(type: "text", nullable: true),
                failure_kind = table.Column<string>(type: "text", nullable: true),
                key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                context = table.Column<string>(type: "text", nullable: true),
                secret = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_jobs", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "outbox",
            schema: "floor",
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
                failure = table.Column<string>(type: "text", nullable: true),
                failure_kind = table.Column<string>(type: "text", nullable: true),
                key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                context = table.Column<string>(type: "text", nullable: true),
                secret = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_outbox", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "tables",
            schema: "floor",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                label = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                seats = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tables", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "work_keys",
            schema: "floor",
            columns: table => new
            {
                scope = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                fingerprint = table.Column<string>(type: "text", nullable: true),
                value = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_work_keys", x => new { x.scope, x.key });
            });

        migrationBuilder.CreateTable(
            name: "work_limits",
            schema: "floor",
            columns: table => new
            {
                name = table.Column<string>(type: "text", nullable: false),
                since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                used = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_work_limits", x => x.name);
            });

        migrationBuilder.CreateTable(
            name: "work_locks",
            schema: "floor",
            columns: table => new
            {
                scope = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_work_locks", x => new { x.scope, x.key });
            });

        migrationBuilder.CreateTable(
            name: "work_schedules",
            schema: "floor",
            columns: table => new
            {
                name = table.Column<string>(type: "text", nullable: false),
                paused_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_work_schedules", x => x.name);
            });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_done_at_dead_at_due_at",
            schema: "floor",
            table: "jobs",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_name_key",
            schema: "floor",
            table: "jobs",
            columns: new[] { "name", "key" });

        migrationBuilder.CreateIndex(
            name: "IX_outbox_done_at_dead_at_due_at",
            schema: "floor",
            table: "outbox",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_outbox_key",
            schema: "floor",
            table: "outbox",
            column: "key");

        migrationBuilder.CreateIndex(
            name: "IX_tables_label",
            schema: "floor",
            table: "tables",
            column: "label",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_work_keys_expires_at",
            schema: "floor",
            table: "work_keys",
            column: "expires_at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "inbox",
            schema: "floor");

        migrationBuilder.DropTable(
            name: "jobs",
            schema: "floor");

        migrationBuilder.DropTable(
            name: "outbox",
            schema: "floor");

        migrationBuilder.DropTable(
            name: "tables",
            schema: "floor");

        migrationBuilder.DropTable(
            name: "work_keys",
            schema: "floor");

        migrationBuilder.DropTable(
            name: "work_limits",
            schema: "floor");

        migrationBuilder.DropTable(
            name: "work_locks",
            schema: "floor");

        migrationBuilder.DropTable(
            name: "work_schedules",
            schema: "floor");
    }
}
