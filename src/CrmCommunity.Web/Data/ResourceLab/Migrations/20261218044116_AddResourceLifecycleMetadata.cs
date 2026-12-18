using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.ResourceLab.Migrations
{
    /// <inheritdoc />
    public partial class AddResourceLifecycleMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DeleteAttemptCount",
                schema: "resourcelab",
                table: "Resources",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeleteClaimedAtUtc",
                schema: "resourcelab",
                table: "Resources",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAtUtc",
                schema: "resourcelab",
                table: "Resources",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HoldReason",
                schema: "resourcelab",
                table: "Resources",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "HoldUntilUtc",
                schema: "resourcelab",
                table: "Resources",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsOnHold",
                schema: "resourcelab",
                table: "Resources",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "LastDeleteError",
                schema: "resourcelab",
                table: "Resources",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PendingDeletionSinceUtc",
                schema: "resourcelab",
                table: "Resources",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UnavailableReason",
                schema: "resourcelab",
                table: "Resources",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeleteMarker",
                schema: "resourcelab",
                table: "ResourceObjects",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAtUtc",
                schema: "resourcelab",
                table: "ResourceObjects",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastDeleteError",
                schema: "resourcelab",
                table: "ResourceObjects",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReleasedAtUtc",
                schema: "resourcelab",
                table: "Attachments",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RetainUntilUtc",
                schema: "resourcelab",
                table: "Attachments",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SoftDeletedAtUtc",
                schema: "resourcelab",
                table: "Attachments",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Resources_Status_UpdatedAtUtc",
                schema: "resourcelab",
                table: "Resources",
                columns: new[] { "Status", "UpdatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Attachments_Status_RetainUntilUtc",
                schema: "resourcelab",
                table: "Attachments",
                columns: new[] { "Status", "RetainUntilUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Resources_Status_UpdatedAtUtc",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropIndex(
                name: "IX_Attachments_Status_RetainUntilUtc",
                schema: "resourcelab",
                table: "Attachments");

            migrationBuilder.DropColumn(
                name: "DeleteAttemptCount",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "DeleteClaimedAtUtc",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "DeletedAtUtc",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "HoldReason",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "HoldUntilUtc",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "IsOnHold",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "LastDeleteError",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "PendingDeletionSinceUtc",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "UnavailableReason",
                schema: "resourcelab",
                table: "Resources");

            migrationBuilder.DropColumn(
                name: "DeleteMarker",
                schema: "resourcelab",
                table: "ResourceObjects");

            migrationBuilder.DropColumn(
                name: "DeletedAtUtc",
                schema: "resourcelab",
                table: "ResourceObjects");

            migrationBuilder.DropColumn(
                name: "LastDeleteError",
                schema: "resourcelab",
                table: "ResourceObjects");

            migrationBuilder.DropColumn(
                name: "ReleasedAtUtc",
                schema: "resourcelab",
                table: "Attachments");

            migrationBuilder.DropColumn(
                name: "RetainUntilUtc",
                schema: "resourcelab",
                table: "Attachments");

            migrationBuilder.DropColumn(
                name: "SoftDeletedAtUtc",
                schema: "resourcelab",
                table: "Attachments");
        }
    }
}
