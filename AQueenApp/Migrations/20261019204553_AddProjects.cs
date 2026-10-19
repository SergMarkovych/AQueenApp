using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AQueen.App.Migrations
{
    /// <inheritdoc />
    public partial class AddProjects : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProjectId",
                table: "Run",
                type: "TEXT",
                maxLength: 26,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Project",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 26, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    WorkingDir = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    NormalizedWorkingDir = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    ChannelId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    DefaultRunMode = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Archived = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Project", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Run_ProjectId",
                table: "Run",
                column: "ProjectId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Project");

            migrationBuilder.DropIndex(
                name: "IX_Run_ProjectId",
                table: "Run");

            migrationBuilder.DropColumn(
                name: "ProjectId",
                table: "Run");
        }
    }
}
