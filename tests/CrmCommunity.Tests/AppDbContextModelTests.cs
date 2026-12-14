using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Tests;

public sealed class AppDbContextModelTests
{
    [Fact]
    public void Model_Uses_Community_Schema_And_Restrict_ForeignKeys()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=ModelCheckOnly;Trusted_Connection=True;")
            .Options;

        using var db = new AppDbContext(options);
        var model = db.Model;

        Assert.Equal(AppDbContext.Schema, model.GetDefaultSchema());

        var userEntity = model.FindEntityType(typeof(CommunityUser))!;
        var externalIdIndex = userEntity.GetIndexes()
            .Single(i => i.Properties.Any(p => p.Name == nameof(CommunityUser.ExternalIdentityId)));
        Assert.True(externalIdIndex.IsUnique);
        Assert.Equal("[ExternalIdentityId] IS NOT NULL", externalIdIndex.GetFilter());

        var postReactionEntity = model.FindEntityType(typeof(PostReaction))!;
        var pkNames = postReactionEntity.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray();
        Assert.Equal([nameof(PostReaction.PostId), nameof(PostReaction.UserId)], pkNames);

        var commentReactionEntity = model.FindEntityType(typeof(CommentReaction))!;
        var commentReactionPk = commentReactionEntity.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray();
        Assert.Equal([nameof(CommentReaction.CommentId), nameof(CommentReaction.UserId)], commentReactionPk);

        var domainTypes = new[] { typeof(Group), typeof(GroupMember), typeof(Post), typeof(Comment), typeof(PostReaction), typeof(CommentReaction), typeof(Attachment) };
        foreach (var type in domainTypes)
        {
            var entityType = model.FindEntityType(type)!;
            foreach (var fk in entityType.GetForeignKeys())
            {
                Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
            }
        }
    }
}
