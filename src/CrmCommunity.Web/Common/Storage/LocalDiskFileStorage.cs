using System.Security.Cryptography;
using CrmCommunity.Web.Common.Abstractions;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Common.Storage;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>
    /// Private root directory outside wwwroot.
    /// </summary>
    public string RootPath { get; set; } = "storage-data";

    public long MaxFileSizeBytes { get; set; } = 10 * 1024 * 1024; // 10 MB
}

public sealed class LocalDiskFileStorage : IFileStorage
{
    private readonly string _canonicalRoot;

    public LocalDiskFileStorage(IOptions<StorageOptions> options, IHostEnvironment env)
    {
        var configured = options.Value.RootPath;
        var resolved = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(env.ContentRootPath, configured);

        _canonicalRoot = Path.GetFullPath(resolved);
        Directory.CreateDirectory(_canonicalRoot);
    }

    public string ProviderName => "Local";

    public async Task<StoredFileResult> SaveAsync(Stream content, DateTimeOffset utcNow, CancellationToken ct = default)
    {
        var storageKey = $"{utcNow:yyyy}/{utcNow:MM}/{Guid.NewGuid():N}.bin";
        var fullPath = ResolveSafePath(storageKey);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;

        await using (var fs = new FileStream(
            fullPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                sha256.AppendData(buffer, 0, read);
                totalBytes += read;
            }
        }

        var hashHex = Convert.ToHexStringLower(sha256.GetHashAndReset());
        return new StoredFileResult(storageKey, totalBytes, hashHex);
    }

    public Task<Stream?> OpenReadAsync(string storageKey, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(storageKey);
        if (!File.Exists(fullPath))
        {
            return Task.FromResult<Stream?>(null);
        }

        Stream stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        return Task.FromResult<Stream?>(stream);
    }

    public Task<bool> DeleteAsync(string storageKey, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(storageKey);
        if (!File.Exists(fullPath))
        {
            return Task.FromResult(false);
        }

        File.Delete(fullPath);
        return Task.FromResult(true);
    }

    public Task<bool> ExistsAsync(string storageKey, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(storageKey);
        return Task.FromResult(File.Exists(fullPath));
    }

    private string ResolveSafePath(string storageKey)
    {
        var normalizedKey = storageKey.Replace('/', Path.DirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(_canonicalRoot, normalizedKey));
        var rootWithSep = _canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _canonicalRoot
            : _canonicalRoot + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Storage key resolved outside configured storage root.");
        }

        return combined;
    }
}
