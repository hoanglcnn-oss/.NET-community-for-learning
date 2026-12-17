using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.ResourceLab.Migrations
{
    /// <inheritdoc />
    public partial class AddResourceJobDurableContext : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AttachmentId",
                schema: "resourcelab",
                table: "ResourceJobs",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ContextId",
                schema: "resourcelab",
                table: "ResourceJobs",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ContextUnit",
                schema: "resourcelab",
                table: "ResourceJobs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CreatedByUserId",
                schema: "resourcelab",
                table: "ResourceJobs",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FileName",
                schema: "resourcelab",
                table: "ResourceJobs",
                type: "nvarchar(260)",
                maxLength: 260,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AttachmentId",
                schema: "resourcelab",
                table: "ResourceJobs");

            migrationBuilder.DropColumn(
                name: "ContextId",
                schema: "resourcelab",
                table: "ResourceJobs");

            migrationBuilder.DropColumn(
                name: "ContextUnit",
                schema: "resourcelab",
                table: "ResourceJobs");

            migrationBuilder.DropColumn(
                name: "CreatedByUserId",
                schema: "resourcelab",
                table: "ResourceJobs");

            migrationBuilder.DropColumn(
                name: "FileName",
                schema: "resourcelab",
                table: "ResourceJobs");
        }
    }
}
