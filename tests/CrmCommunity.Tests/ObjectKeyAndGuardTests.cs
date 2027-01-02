using CrmCommunity.Web.Services.ResourceManagement.Storage;

namespace CrmCommunity.Tests;

public class ObjectKeyAndGuardTests
{
    [Fact]
    public void BuildKey_GeneratesCanonicalKeys_ForAllResourceTypes()
    {
        var guard = new ObjectStorageBoundaryGuard("poc_lab/");
        var builder = new ObjectKeyBuilder(guard);

        Assert.Equal(
            "poc_lab/mxh/LAB00001/images/res1/thumbnail.webp",
            builder.BuildKey("mxh", "LAB00001", ResourceObjectType.Images, "res1", "thumbnail.webp"));

        Assert.Equal(
            "poc_lab/mxh/LAB00001/documents/res2/final.pdf",
            builder.BuildKey("mxh", "LAB00001", ResourceObjectType.Documents, "res2", "final.pdf"));

        Assert.Equal(
            "poc_lab/mxh/LAB00001/videos/res3/720p/seg001.ts",
            builder.BuildKey("mxh", "LAB00001", ResourceObjectType.Videos, "res3", "720p/seg001.ts"));
    }

    [Theory]
    [InlineData("MXH", "LAB00001", "res1", "thumbnail.webp")]
    [InlineData("mxh", "../other", "res1", "thumbnail.webp")]
    [InlineData("mxh", "LAB00001", "res/1", "thumbnail.webp")]
    [InlineData("mxh", "LAB00001", "res1", "/thumbnail.webp")]
    [InlineData("mxh", "LAB00001", "res1", "../secret.webp")]
    [InlineData("mxh", "LAB00001", "res1", "a//b.webp")]
    [InlineData("mxh", "LAB00001", "res1", "bad name.webp")]
    public void BuildKey_RejectsUnsafeSegments(string module, string scope, string id, string objectPath)
    {
        var guard = new ObjectStorageBoundaryGuard("poc_lab/");
        var builder = new ObjectKeyBuilder(guard);

        Assert.Throws<ArgumentException>(() =>
            builder.BuildKey(module, scope, ResourceObjectType.Images, id, objectPath));
    }

    [Fact]
    public void BoundaryGuard_EnforcesPrefixAndFlags()
    {
        var guard = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: false, deleteEnabled: false);

        Assert.Throws<InvalidOperationException>(() => guard.EnsureKeyInBoundary("mxh/DV00003/images/a.png"));
        Assert.Throws<InvalidOperationException>(() => guard.EnsureWriteAllowed("poc_lab/mxh/LAB00001/images/1/a.webp"));
        Assert.Throws<InvalidOperationException>(() => guard.EnsureDeleteAllowed("poc_lab/mxh/LAB00001/images/1/a.webp"));
    }
}
