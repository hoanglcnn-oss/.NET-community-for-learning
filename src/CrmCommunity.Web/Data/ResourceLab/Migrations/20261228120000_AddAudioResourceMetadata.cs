using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.ResourceLab.Migrations
{
    /// <inheritdoc />
    public partial class AddAudioResourceMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "DurationSeconds",
                schema: "resourcelab",
                table: "ResourceObjects",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AudioMetadataJson",
                schema: "resourcelab",
                table: "ResourceObjects",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DurationSeconds",
                schema: "resourcelab",
                table: "ResourceObjects");

            migrationBuilder.DropColumn(
                name: "AudioMetadataJson",
                schema: "resourcelab",
                table: "ResourceObjects");
        }
    }
}
