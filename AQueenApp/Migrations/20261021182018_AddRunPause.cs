using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AQueen.App.Migrations
{
    /// <inheritdoc />
    public partial class AddRunPause : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PauseExpiresAt",
                table: "Run",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PauseFingerprint",
                table: "Run",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PausedAt",
                table: "Run",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PausedQuestion",
                table: "Run",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PausedStep",
                table: "Run",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PauseTtlDays",
                table: "Project",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ResumedAt",
                table: "Run",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PauseNotifiedAt",
                table: "RunBinding",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ADR-0021 Reversal: an older binary cannot read the Paused status, so a run
            // still paused is ended as an expired pause before its pause columns go.
            migrationBuilder.Sql(
                "UPDATE Run SET Status = 'Stopped', Error = 'PauseExpired', CompletedAt = COALESCE(PausedAt, CreatedAt) WHERE Status = 'Paused';");

            // Plain DROP COLUMN, not EF's SQLite table rebuild: the rebuild recreates Run from
            // the previous migration's model, and AddInboxReceipt's model lacked Run.Source
            // (AddRunSource was merged in parallel) until AB#846 patched it; the plain drop keeps
            // this Down independent of that model.
            foreach (var column in new[] { "PauseExpiresAt", "PauseFingerprint", "PausedAt", "PausedQuestion", "PausedStep", "ResumedAt" })
            {
                migrationBuilder.Sql($"ALTER TABLE \"Run\" DROP COLUMN \"{column}\";");
            }

            migrationBuilder.Sql("ALTER TABLE \"Project\" DROP COLUMN \"PauseTtlDays\";");
            migrationBuilder.Sql("ALTER TABLE \"RunBinding\" DROP COLUMN \"PauseNotifiedAt\";");
        }
    }
}
