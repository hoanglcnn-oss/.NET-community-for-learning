using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.ResourceLab.Migrations
{
    /// <inheritdoc />
    public partial class InitialResourceLab : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "resourcelab");

            migrationBuilder.CreateTable(
                name: "Resources",
                schema: "resourcelab",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OwnerModule = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    OwnerScope = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ResourceType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SourceHash = table.Column<string>(type: "char(64)", fixedLength: true, maxLength: 64, nullable: false),
                    SourceSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    ProfileId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ProfileVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Resources", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Attachments",
                schema: "resourcelab",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ContextId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ContextUnit = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ResourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(260)", maxLength: 260, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Attachments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Attachments_Resources_ResourceId",
                        column: x => x.ResourceId,
                        principalSchema: "resourcelab",
                        principalTable: "Resources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ResourceJobs",
                schema: "resourcelab",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ResourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    JobType = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    WorkspacePath = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    AttemptCount = table.Column<int>(type: "int", nullable: false),
                    LastError = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ResourceJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ResourceJobs_Resources_ResourceId",
                        column: x => x.ResourceId,
                        principalSchema: "resourcelab",
                        principalTable: "Resources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ResourceObjects",
                schema: "resourcelab",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ResourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ObjectKey = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    Role = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    IsRequired = table.Column<bool>(type: "bit", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    OutputHash = table.Column<string>(type: "char(64)", fixedLength: true, maxLength: 64, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ResourceObjects", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ResourceObjects_Resources_ResourceId",
                        column: x => x.ResourceId,
                        principalSchema: "resourcelab",
                        principalTable: "Resources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Attachments_ContextId_ContextUnit",
                schema: "resourcelab",
                table: "Attachments",
                columns: new[] { "ContextId", "ContextUnit" });

            migrationBuilder.CreateIndex(
                name: "IX_Attachments_ResourceId",
                schema: "resourcelab",
                table: "Attachments",
                column: "ResourceId");

            migrationBuilder.CreateIndex(
                name: "IX_ResourceJobs_ResourceId",
                schema: "resourcelab",
                table: "ResourceJobs",
                column: "ResourceId");

            migrationBuilder.CreateIndex(
                name: "IX_ResourceJobs_Status_CreatedAtUtc",
                schema: "resourcelab",
                table: "ResourceJobs",
                columns: new[] { "Status", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ResourceObjects_ResourceId_ObjectKey",
                schema: "resourcelab",
                table: "ResourceObjects",
                columns: new[] { "ResourceId", "ObjectKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Resources_ActiveIdentity",
                schema: "resourcelab",
                table: "Resources",
                columns: new[] { "OwnerModule", "OwnerScope", "SourceHash", "ProfileId", "ProfileVersion" },
                unique: true,
                filter: "[Status] IN ('Pending', 'Ready', 'PendingDeletion')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Attachments",
                schema: "resourcelab");

            migrationBuilder.DropTable(
                name: "ResourceJobs",
                schema: "resourcelab");

            migrationBuilder.DropTable(
                name: "ResourceObjects",
                schema: "resourcelab");

            migrationBuilder.DropTable(
                name: "Resources",
                schema: "resourcelab");
        }
    }
}
