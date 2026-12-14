using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrmCommunity.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class RenamePostLikesToPostReactions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PostLikes_Posts_PostId",
                schema: "community",
                table: "PostLikes");

            migrationBuilder.DropForeignKey(
                name: "FK_PostLikes_Users_UserId",
                schema: "community",
                table: "PostLikes");

            migrationBuilder.DropPrimaryKey(
                name: "PK_PostLikes",
                schema: "community",
                table: "PostLikes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PostLikes_ReactionType",
                schema: "community",
                table: "PostLikes");

            migrationBuilder.RenameTable(
                name: "PostLikes",
                schema: "community",
                newName: "PostReactions",
                newSchema: "community");

            migrationBuilder.RenameIndex(
                name: "IX_PostLikes_UserId",
                schema: "community",
                table: "PostReactions",
                newName: "IX_PostReactions_UserId");

            migrationBuilder.AddPrimaryKey(
                name: "PK_PostReactions",
                schema: "community",
                table: "PostReactions",
                columns: new[] { "PostId", "UserId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_PostReactions_ReactionType",
                schema: "community",
                table: "PostReactions",
                sql: "[ReactionType] IN ('Like', 'Love', 'Haha', 'Wow', 'Sad', 'Angry')");

            migrationBuilder.AddForeignKey(
                name: "FK_PostReactions_Posts_PostId",
                schema: "community",
                table: "PostReactions",
                column: "PostId",
                principalSchema: "community",
                principalTable: "Posts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_PostReactions_Users_UserId",
                schema: "community",
                table: "PostReactions",
                column: "UserId",
                principalSchema: "community",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PostReactions_Posts_PostId",
                schema: "community",
                table: "PostReactions");

            migrationBuilder.DropForeignKey(
                name: "FK_PostReactions_Users_UserId",
                schema: "community",
                table: "PostReactions");

            migrationBuilder.DropPrimaryKey(
                name: "PK_PostReactions",
                schema: "community",
                table: "PostReactions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PostReactions_ReactionType",
                schema: "community",
                table: "PostReactions");

            migrationBuilder.RenameTable(
                name: "PostReactions",
                schema: "community",
                newName: "PostLikes",
                newSchema: "community");

            migrationBuilder.RenameIndex(
                name: "IX_PostReactions_UserId",
                schema: "community",
                table: "PostLikes",
                newName: "IX_PostLikes_UserId");

            migrationBuilder.AddPrimaryKey(
                name: "PK_PostLikes",
                schema: "community",
                table: "PostLikes",
                columns: new[] { "PostId", "UserId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_PostLikes_ReactionType",
                schema: "community",
                table: "PostLikes",
                sql: "[ReactionType] IN ('Like', 'Love', 'Haha', 'Wow', 'Sad', 'Angry')");

            migrationBuilder.AddForeignKey(
                name: "FK_PostLikes_Posts_PostId",
                schema: "community",
                table: "PostLikes",
                column: "PostId",
                principalSchema: "community",
                principalTable: "Posts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_PostLikes_Users_UserId",
                schema: "community",
                table: "PostLikes",
                column: "UserId",
                principalSchema: "community",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
