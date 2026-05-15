using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AQueen.App.Migrations
{
    /// <inheritdoc />
    public partial class InitialRunIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Run",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "TEXT", maxLength: 26, nullable: false),
                    Goal = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    WorkingDir = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    OutcomeJson = table.Column<string>(type: "TEXT", nullable: true),
                    Error = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Run", x => x.RunId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Run_CreatedAt",
                table: "Run",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Run_Status",
                table: "Run",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Run");
        }
    }
}
