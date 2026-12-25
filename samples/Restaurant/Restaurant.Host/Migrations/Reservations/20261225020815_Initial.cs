using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Restaurant.Host.Migrations.Reservations;

/// <inheritdoc />
public partial class _20261225020815_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "reservations");

        migrationBuilder.CreateTable(
            name: "attendances",
            schema: "reservations",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                state_version = table.Column<long>(type: "bigint", nullable: false),
                ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                held_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                give_up_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_attendances", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "inbox",
            schema: "reservations",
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
            schema: "reservations",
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
            schema: "reservations",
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
            name: "reservations",
            schema: "reservations",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                guest = table.Column<Guid>(type: "uuid", nullable: true),
                name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                party = table.Column<int>(type: "integer", nullable: false),
                table = table.Column<Guid>(type: "uuid", nullable: true),
                starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                held_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                reminded = table.Column<bool>(type: "boolean", nullable: true),
                seated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                left_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                reason = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_reservations", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "waitlist_entries",
            schema: "reservations",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                guest = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                party = table.Column<int>(type: "integer", nullable: false),
                evening = table.Column<DateOnly>(type: "date", nullable: false),
                from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                reservation = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_waitlist_entries", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "work_keys",
            schema: "reservations",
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
            schema: "reservations",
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
            schema: "reservations",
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
            schema: "reservations",
            columns: table => new
            {
                name = table.Column<string>(type: "text", nullable: false),
                paused_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_work_schedules", x => x.name);
            });

        migrationBuilder.CreateTable(
            name: "attendance_history",
            schema: "reservations",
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
                table.PrimaryKey("PK_attendance_history", x => new { x.workflow_id, x.version });
                table.ForeignKey(
                    name: "FK_attendance_history_attendances_workflow_id",
                    column: x => x.workflow_id,
                    principalSchema: "reservations",
                    principalTable: "attendances",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_attendances_state_ended_at",
            schema: "reservations",
            table: "attendances",
            columns: new[] { "state", "ended_at" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_done_at_dead_at_due_at",
            schema: "reservations",
            table: "jobs",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_name_key",
            schema: "reservations",
            table: "jobs",
            columns: new[] { "name", "key" });

        migrationBuilder.CreateIndex(
            name: "IX_outbox_done_at_dead_at_due_at",
            schema: "reservations",
            table: "outbox",
            columns: new[] { "done_at", "dead_at", "due_at" });

        migrationBuilder.CreateIndex(
            name: "IX_outbox_key",
            schema: "reservations",
            table: "outbox",
            column: "key");

        migrationBuilder.CreateIndex(
            name: "IX_reservations_guest",
            schema: "reservations",
            table: "reservations",
            column: "guest");

        migrationBuilder.CreateIndex(
            name: "IX_reservations_starts_at",
            schema: "reservations",
            table: "reservations",
            column: "starts_at");

        migrationBuilder.CreateIndex(
            name: "IX_reservations_table",
            schema: "reservations",
            table: "reservations",
            column: "table",
            unique: true,
            filter: "state = 'Seated'");

        migrationBuilder.CreateIndex(
            name: "IX_waitlist_entries_guest_evening",
            schema: "reservations",
            table: "waitlist_entries",
            columns: new[] { "guest", "evening" },
            unique: true,
            filter: "state = 'Waiting'");

        migrationBuilder.CreateIndex(
            name: "IX_work_keys_expires_at",
            schema: "reservations",
            table: "work_keys",
            column: "expires_at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "attendance_history",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "inbox",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "jobs",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "outbox",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "reservations",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "waitlist_entries",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "work_keys",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "work_limits",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "work_locks",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "work_schedules",
            schema: "reservations");

        migrationBuilder.DropTable(
            name: "attendances",
            schema: "reservations");
    }
}
