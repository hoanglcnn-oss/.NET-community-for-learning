using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.ResourceLab.Migrations
{
    /// <inheritdoc />
    public partial class AddResourceObjectImageRoleCoverageAndDimensions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Height",
                schema: "resourcelab",
                table: "ResourceObjects",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ImageRoles",
                schema: "resourcelab",
                table: "ResourceObjects",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Width",
                schema: "resourcelab",
                table: "ResourceObjects",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Height",
                schema: "resourcelab",
                table: "ResourceObjects");

            migrationBuilder.DropColumn(
                name: "ImageRoles",
                schema: "resourcelab",
                table: "ResourceObjects");

            migrationBuilder.DropColumn(
                name: "Width",
                schema: "resourcelab",
                table: "ResourceObjects");
        }
    }
}
