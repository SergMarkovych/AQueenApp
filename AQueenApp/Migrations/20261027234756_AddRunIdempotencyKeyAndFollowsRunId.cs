using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AQueen.App.Migrations
{
    /// <inheritdoc />
    public partial class AddRunIdempotencyKeyAndFollowsRunId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FollowsRunId",
                table: "Run",
                type: "TEXT",
                maxLength: 26,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                table: "Run",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Run_IdempotencyKey",
                table: "Run",
                column: "IdempotencyKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Run_IdempotencyKey",
                table: "Run");

            migrationBuilder.DropColumn(
                name: "FollowsRunId",
                table: "Run");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                table: "Run");
        }
    }
}
