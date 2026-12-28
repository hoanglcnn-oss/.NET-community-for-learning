using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.ResourceLab.Migrations
{
    /// <inheritdoc />
    public partial class NormalizeProcessingProfileIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Normalize the legacy profile IDs across every resource status while keeping
            // Resource IDs, ProfileVersion, hashes, attachments, objects, object keys, jobs
            // and lifecycle metadata untouched.
            //
            // Abort before updating if normalization would create a duplicate active identity
            // under the existing filtered unique index UX_Resources_ActiveIdentity:
            // (OwnerModule, OwnerScope, SourceHash, ProfileId, ProfileVersion)
            // WHERE Status IN ('Pending', 'Ready', 'PendingDeletion').
            migrationBuilder.Sql(
                """
                IF EXISTS (
                    SELECT 1
                    FROM (
                        SELECT
                            r.[OwnerModule],
                            r.[OwnerScope],
                            r.[SourceHash],
                            r.[ProfileVersion],
                            CASE r.[ProfileId]
                                WHEN 'image-webp-v1' THEN 'image-webp'
                                WHEN 'image-adaptive-v1' THEN 'image-adaptive'
                                WHEN 'doc-pdf-preserve-v1' THEN 'doc-pdf-preserve'
                                WHEN 'doc-pdf-lossless-v1' THEN 'doc-pdf-lossless'
                                WHEN 'doc-pdf-balanced-v1' THEN 'doc-pdf-balanced'
                                WHEN 'video-hls-h264-v1' THEN 'video-hls-h264'
                                ELSE r.[ProfileId]
                            END AS [NormalizedProfileId]
                        FROM [resourcelab].[Resources] AS r
                        WHERE r.[Status] IN ('Pending', 'Ready', 'PendingDeletion')
                    ) AS normalized
                    GROUP BY
                        normalized.[OwnerModule],
                        normalized.[OwnerScope],
                        normalized.[SourceHash],
                        normalized.[NormalizedProfileId],
                        normalized.[ProfileVersion]
                    HAVING COUNT(*) > 1
                )
                BEGIN
                    ;THROW 51000, 'Cannot normalize processing profile IDs: resulting active resource identities conflict under UX_Resources_ActiveIdentity.', 1;
                END;

                UPDATE [resourcelab].[Resources]
                SET [ProfileId] = CASE [ProfileId]
                    WHEN 'image-webp-v1' THEN 'image-webp'
                    WHEN 'image-adaptive-v1' THEN 'image-adaptive'
                    WHEN 'doc-pdf-preserve-v1' THEN 'doc-pdf-preserve'
                    WHEN 'doc-pdf-lossless-v1' THEN 'doc-pdf-lossless'
                    WHEN 'doc-pdf-balanced-v1' THEN 'doc-pdf-balanced'
                    WHEN 'video-hls-h264-v1' THEN 'video-hls-h264'
                    ELSE [ProfileId]
                END
                WHERE [ProfileId] IN (
                    'image-webp-v1',
                    'image-adaptive-v1',
                    'doc-pdf-preserve-v1',
                    'doc-pdf-lossless-v1',
                    'doc-pdf-balanced-v1',
                    'video-hls-h264-v1'
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Do not blindly map canonical IDs back to legacy IDs: resources created after
            // this migration legitimately use the canonical IDs and cannot be distinguished
            // from migrated rows without external history. Restore from backup or perform a
            // reviewed manual reconciliation if rollback is required.
            throw new NotSupportedException(
                "Rolling back NormalizeProcessingProfileIds automatically is not supported because canonical profile IDs may belong to resources created after the migration. Restore from a pre-migration backup or perform a reviewed manual reconciliation.");
        }
    }
}
