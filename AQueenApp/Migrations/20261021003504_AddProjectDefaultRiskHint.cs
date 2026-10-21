using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AQueen.App.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectDefaultRiskHint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DefaultRiskHint",
                table: "Project",
                type: "TEXT",
                maxLength: 20,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DefaultRiskHint",
                table: "Project");
        }
    }
}
