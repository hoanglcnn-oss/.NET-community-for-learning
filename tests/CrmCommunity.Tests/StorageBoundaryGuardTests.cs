using ResourceLab.StorageSmoke;

namespace CrmCommunity.Tests;

public class StorageBoundaryGuardTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("poc_lab")]
    [InlineData("/poc_lab/")]
    [InlineData("poc_lab\\")]
    [InlineData("poc_lab/../mxh/")]
    [InlineData("poc_lab//sub/")]
    [InlineData("poc lab/")]
    public void Constructor_RejectsInvalidBasePrefix(string invalidPrefix)
    {
        Assert.Throws<ArgumentException>(() => new StorageBoundaryGuard(invalidPrefix));
    }

    [Theory]
    [InlineData("mxh/DV00003/images/a.png")]
    [InlineData("poc_lab_other/a.txt")]
    [InlineData("poc_lab/")]
    [InlineData("/poc_lab/a.txt")]
    [InlineData("poc_lab/../mxh/a.txt")]
    [InlineData("poc_lab/sub//a.txt")]
    [InlineData("poc_lab/a\\b.txt")]
    [InlineData("poc_lab/a b.txt")]
    [InlineData("")]
    public void EnsureKeyInBoundary_RejectsOutOfBoundsOrUnsafeKeys(string key)
    {
        var guard = new StorageBoundaryGuard("poc_lab/");
        Assert.ThrowsAny<Exception>(() => guard.EnsureKeyInBoundary(key));
    }

    [Fact]
    public void EnsureListPrefix_RejectsEmptyAndForeignPrefix_AcceptsScopedPrefix()
    {
        var guard = new StorageBoundaryGuard("poc_lab/");

        Assert.ThrowsAny<Exception>(() => guard.EnsureListPrefix(""));
        Assert.Throws<InvalidOperationException>(() => guard.EnsureListPrefix("mxh/"));
        Assert.Throws<InvalidOperationException>(() => guard.EnsureListPrefix("poc_lab_other/"));

        Assert.Equal("poc_lab/", guard.EnsureListPrefix("poc_lab/"));
        Assert.Equal("poc_lab/smoke/", guard.EnsureListPrefix("poc_lab/smoke/"));
    }

    [Fact]
    public void EnsureWriteAllowed_RequiresWriteEnabledAndValidBoundary()
    {
        var readOnlyGuard = new StorageBoundaryGuard("poc_lab/", writeEnabled: false, deleteEnabled: false);
        Assert.Throws<InvalidOperationException>(() => readOnlyGuard.EnsureWriteAllowed("poc_lab/smoke/run1/a.txt"));

        var writeGuard = new StorageBoundaryGuard("poc_lab/", writeEnabled: true, deleteEnabled: false);
        writeGuard.EnsureWriteAllowed("poc_lab/smoke/run1/a.txt");
        Assert.Throws<InvalidOperationException>(() => writeGuard.EnsureWriteAllowed("mxh/a.txt"));
    }

    [Fact]
    public void EnsureDeleteAllowed_RequiresDeleteEnabledAndExactTrackedInventory()
    {
        var noDeleteGuard = new StorageBoundaryGuard("poc_lab/", writeEnabled: true, deleteEnabled: false);
        noDeleteGuard.TrackCreatedKey("poc_lab/smoke/run1/a.txt");
        Assert.Throws<InvalidOperationException>(() => noDeleteGuard.EnsureDeleteAllowed("poc_lab/smoke/run1/a.txt"));

        var fullGuard = new StorageBoundaryGuard("poc_lab/", writeEnabled: true, deleteEnabled: true);
        Assert.Throws<InvalidOperationException>(() => fullGuard.EnsureDeleteAllowed("poc_lab/smoke/run1/untracked.txt"));

        fullGuard.TrackCreatedKey("poc_lab/smoke/run1/created.txt");
        fullGuard.EnsureDeleteAllowed("poc_lab/smoke/run1/created.txt");
    }

    [Fact]
    public void CreateScopedSmokeKey_GeneratesSafeKey_AndRejectsUnsafeSegments()
    {
        var guard = new StorageBoundaryGuard("poc_lab/");
        var key = guard.CreateScopedSmokeKey("run-01", "smoke.txt");
        Assert.Equal("poc_lab/smoke/run-01/smoke.txt", key);

        Assert.Throws<ArgumentException>(() => guard.CreateScopedSmokeKey("../escape", "smoke.txt"));
        Assert.Throws<ArgumentException>(() => guard.CreateScopedSmokeKey("run-01", "a/b.txt"));
    }
}
