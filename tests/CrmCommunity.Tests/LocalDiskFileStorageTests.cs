using System.Text;
using CrmCommunity.Web.Common.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Tests;

public sealed class LocalDiskFileStorageTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"crm-community-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task Save_Read_Delete_RoundTrip_Works_And_Computes_Sha256()
    {
        var storage = CreateStorage();
        var payload = Encoding.UTF8.GetBytes("hello private binary storage");
        await using var input = new MemoryStream(payload);

        var saved = await storage.SaveAsync(input, new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));

        Assert.StartsWith("2026/11/", saved.StorageKey);
        Assert.EndsWith(".bin", saved.StorageKey);
        Assert.Equal(payload.Length, saved.SizeBytes);
        Assert.Equal(64, saved.Sha256Hash.Length);
        Assert.True(await storage.ExistsAsync(saved.StorageKey));

        await using (var readStream = await storage.OpenReadAsync(saved.StorageKey))
        {
            Assert.NotNull(readStream);
            using var ms = new MemoryStream();
            await readStream!.CopyToAsync(ms);
            Assert.Equal(payload, ms.ToArray());
        }

        Assert.True(await storage.DeleteAsync(saved.StorageKey));
        Assert.False(await storage.ExistsAsync(saved.StorageKey));
    }

    [Fact]
    public async Task PathTraversal_Key_Is_Rejected()
    {
        var storage = CreateStorage();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.OpenReadAsync("../../windows/win.ini"));
    }

    private LocalDiskFileStorage CreateStorage()
    {
        var options = Options.Create(new StorageOptions { RootPath = _tempRoot });
        var env = new StubHostEnvironment(_tempRoot);
        return new LocalDiskFileStorage(options, env);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class StubHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "CrmCommunity.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
