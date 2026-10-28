using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AQueen.App.Migrations
{
    /// <inheritdoc />
    public partial class AddRunShipState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ShipBaseBranch",
                table: "Run",
                type: "TEXT",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShipBranch",
                table: "Run",
                type: "TEXT",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShipCommit",
                table: "Run",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShipState",
                table: "Run",
                type: "TEXT",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ShippedAt",
                table: "Run",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ShipBaseBranch",
                table: "Run");

            migrationBuilder.DropColumn(
                name: "ShipBranch",
                table: "Run");

            migrationBuilder.DropColumn(
                name: "ShipCommit",
                table: "Run");

            migrationBuilder.DropColumn(
                name: "ShipState",
                table: "Run");

            migrationBuilder.DropColumn(
                name: "ShippedAt",
                table: "Run");
        }
    }
}
