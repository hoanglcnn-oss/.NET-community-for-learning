using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.ResourceLab.Migrations
{
    /// <inheritdoc />
    public partial class AddAudioTranscriptionModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TranscriptionProfileId",
                schema: "resourcelab",
                table: "ResourceJobs",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TranscriptionProfileVersion",
                schema: "resourcelab",
                table: "ResourceJobs",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AudioTranscriptions",
                schema: "resourcelab",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ResourceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TranscriptionProfileId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    TranscriptionProfileVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    TranscriptText = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SegmentsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AudioTranscriptions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AudioTranscriptions_Resources_ResourceId",
                        column: x => x.ResourceId,
                        principalSchema: "resourcelab",
                        principalTable: "Resources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            // Filtered unique index: chỉ chặn tối đa một STT job đang Queued/Running cho cùng
            // (ResourceId, JobType, TranscriptionProfileId, TranscriptionProfileVersion).
            // Video job có transcription identity NULL nên bị loại khỏi filter; job terminal
            // (Succeeded/Failed) cũng ra khỏi filter để cho phép retry tạo job mới.
            migrationBuilder.CreateIndex(
                name: "UX_ResourceJobs_ActiveTranscriptionIdentity",
                schema: "resourcelab",
                table: "ResourceJobs",
                columns: new[] { "ResourceId", "JobType", "TranscriptionProfileId", "TranscriptionProfileVersion" },
                unique: true,
                filter: "[Status] IN ('Queued', 'Running') AND [JobType] = 'audio-transcription' AND [ResourceId] IS NOT NULL AND [TranscriptionProfileId] IS NOT NULL AND [TranscriptionProfileVersion] IS NOT NULL");

            // Mỗi transcription identity (ResourceId + profile + version) chỉ lưu một transcript.
            migrationBuilder.CreateIndex(
                name: "UX_AudioTranscriptions_Identity",
                schema: "resourcelab",
                table: "AudioTranscriptions",
                columns: new[] { "ResourceId", "TranscriptionProfileId", "TranscriptionProfileVersion" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AudioTranscriptions",
                schema: "resourcelab");

            migrationBuilder.DropIndex(
                name: "UX_ResourceJobs_ActiveTranscriptionIdentity",
                schema: "resourcelab",
                table: "ResourceJobs");

            migrationBuilder.DropColumn(
                name: "TranscriptionProfileId",
                schema: "resourcelab",
                table: "ResourceJobs");

            migrationBuilder.DropColumn(
                name: "TranscriptionProfileVersion",
                schema: "resourcelab",
                table: "ResourceJobs");
        }
    }
}
