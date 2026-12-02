using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCommentReactions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UpdatedAtUtc",
                schema: "community",
                table: "PostLikes",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CommentReactions",
                schema: "community",
                columns: table => new
                {
                    CommentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReactionType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommentReactions", x => new { x.CommentId, x.UserId });
                    table.CheckConstraint("CK_CommentReactions_ReactionType", "[ReactionType] IN ('Like', 'Love', 'Haha', 'Wow', 'Sad', 'Angry')");
                    table.ForeignKey(
                        name: "FK_CommentReactions_Comments_CommentId",
                        column: x => x.CommentId,
                        principalSchema: "community",
                        principalTable: "Comments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CommentReactions_Users_UserId",
                        column: x => x.UserId,
                        principalSchema: "community",
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_PostLikes_ReactionType",
                schema: "community",
                table: "PostLikes",
                sql: "[ReactionType] IN ('Like', 'Love', 'Haha', 'Wow', 'Sad', 'Angry')");

            migrationBuilder.CreateIndex(
                name: "IX_CommentReactions_UserId",
                schema: "community",
                table: "CommentReactions",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CommentReactions",
                schema: "community");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PostLikes_ReactionType",
                schema: "community",
                table: "PostLikes");

            migrationBuilder.DropColumn(
                name: "UpdatedAtUtc",
                schema: "community",
                table: "PostLikes");
        }
    }
}
