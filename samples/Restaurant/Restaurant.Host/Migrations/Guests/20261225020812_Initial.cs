using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Restaurant.Host.Migrations.Guests;

/// <inheritdoc />
public partial class _20261225020812_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "guests");

        migrationBuilder.CreateTable(
            name: "guests",
            schema: "guests",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                email = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                wishes = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                missed = table.Column<int>(type: "integer", nullable: true),
                since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_guests", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "inbox",
            schema: "guests",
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
            schema: "guests",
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
            name: "messages",
            schema: "guests",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                guest = table.Column<Guid>(type: "uuid", nullable: false),
                text = table.Column<string>(type: "text", nullable: false),
                at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_messages", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "outbox",
            schema: "guests",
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
            name: "work_keys",
            schema: "guests",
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
            schema: "guests",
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
            schema: "guests",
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
            schema: "guests",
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
            schema: "guests",
            table: "jobs",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_name_key",
            schema: "guests",
            table: "jobs",
            columns: new[] { "name", "key" });

        migrationBuilder.CreateIndex(
            name: "IX_messages_guest_at",
            schema: "guests",
            table: "messages",
            columns: new[] { "guest", "at" });

        migrationBuilder.CreateIndex(
            name: "IX_outbox_done_at_dead_at_due_at",
            schema: "guests",
            table: "outbox",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_outbox_key",
            schema: "guests",
            table: "outbox",
            column: "key");

        migrationBuilder.CreateIndex(
            name: "IX_work_keys_expires_at",
            schema: "guests",
            table: "work_keys",
            column: "expires_at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "guests",
            schema: "guests");

        migrationBuilder.DropTable(
            name: "inbox",
            schema: "guests");

        migrationBuilder.DropTable(
            name: "jobs",
            schema: "guests");

        migrationBuilder.DropTable(
            name: "messages",
            schema: "guests");

        migrationBuilder.DropTable(
            name: "outbox",
            schema: "guests");

        migrationBuilder.DropTable(
            name: "work_keys",
            schema: "guests");

        migrationBuilder.DropTable(
            name: "work_limits",
            schema: "guests");

        migrationBuilder.DropTable(
            name: "work_locks",
            schema: "guests");

        migrationBuilder.DropTable(
            name: "work_schedules",
            schema: "guests");
    }
}
