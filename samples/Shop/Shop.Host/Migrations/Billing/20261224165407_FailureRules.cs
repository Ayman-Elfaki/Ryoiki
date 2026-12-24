using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Shop.Host.Migrations.Billing;

/// <inheritdoc />
public partial class _20261224165407_FailureRules : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "context",
            schema: "billing",
            table: "outbox",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "failure_kind",
            schema: "billing",
            table: "outbox",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "key",
            schema: "billing",
            table: "outbox",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "context",
            schema: "billing",
            table: "jobs",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "expires_at",
            schema: "billing",
            table: "jobs",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "failure_kind",
            schema: "billing",
            table: "jobs",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "key",
            schema: "billing",
            table: "jobs",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "failure_kind",
            schema: "billing",
            table: "inbox",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "outcome",
            schema: "billing",
            table: "inbox",
            type: "character varying(20)",
            maxLength: 20,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "reason",
            schema: "billing",
            table: "inbox",
            type: "text",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "work_keys",
            schema: "billing",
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
            schema: "billing",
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
            schema: "billing",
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
            schema: "billing",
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
            name: "IX_outbox_name_key",
            schema: "billing",
            table: "outbox",
            columns: new[] { "name", "key" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_name_key",
            schema: "billing",
            table: "jobs",
            columns: new[] { "name", "key" });

        migrationBuilder.CreateIndex(
            name: "IX_work_keys_expires_at",
            schema: "billing",
            table: "work_keys",
            column: "expires_at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "work_keys",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "work_limits",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "work_locks",
            schema: "billing");

        migrationBuilder.DropTable(
            name: "work_schedules",
            schema: "billing");

        migrationBuilder.DropIndex(
            name: "IX_outbox_name_key",
            schema: "billing",
            table: "outbox");

        migrationBuilder.DropIndex(
            name: "IX_jobs_name_key",
            schema: "billing",
            table: "jobs");

        migrationBuilder.DropColumn(
            name: "context",
            schema: "billing",
            table: "outbox");

        migrationBuilder.DropColumn(
            name: "failure_kind",
            schema: "billing",
            table: "outbox");

        migrationBuilder.DropColumn(
            name: "key",
            schema: "billing",
            table: "outbox");

        migrationBuilder.DropColumn(
            name: "context",
            schema: "billing",
            table: "jobs");

        migrationBuilder.DropColumn(
            name: "expires_at",
            schema: "billing",
            table: "jobs");

        migrationBuilder.DropColumn(
            name: "failure_kind",
            schema: "billing",
            table: "jobs");

        migrationBuilder.DropColumn(
            name: "key",
            schema: "billing",
            table: "jobs");

        migrationBuilder.DropColumn(
            name: "failure_kind",
            schema: "billing",
            table: "inbox");

        migrationBuilder.DropColumn(
            name: "outcome",
            schema: "billing",
            table: "inbox");

        migrationBuilder.DropColumn(
            name: "reason",
            schema: "billing",
            table: "inbox");
    }
}
