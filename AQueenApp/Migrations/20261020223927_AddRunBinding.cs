using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AQueen.App.Migrations
{
    /// <inheritdoc />
    public partial class AddRunBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RunBinding",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "TEXT", maxLength: 26, nullable: false),
                    ChannelId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ThreadId = table.Column<int>(type: "INTEGER", nullable: true),
                    BoundAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CompletionNotifiedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    TopicClosedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunBinding", x => x.RunId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RunBinding_ChannelId_ThreadId",
                table: "RunBinding",
                columns: new[] { "ChannelId", "ThreadId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RunBinding");
        }
    }
}
