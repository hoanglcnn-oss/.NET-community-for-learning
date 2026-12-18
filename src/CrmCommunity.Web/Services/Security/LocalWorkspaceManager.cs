using System.Text.RegularExpressions;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Security;

public sealed partial class LocalWorkspaceManager
{
    private readonly string _rootPath;

    public string RootPath => _rootPath;

    public LocalWorkspaceManager(IOptions<WorkspaceOptions> options, IHostEnvironment env)
        : this(
            ResolveConfiguredRoot(options.Value.RootPath, env.ContentRootPath),
            Path.Combine(env.ContentRootPath, "wwwroot"))
    {
    }

    public LocalWorkspaceManager(string rootPath, string? webRootPath = null)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new ArgumentException("Workspace RootPath must not be empty.", nameof(rootPath));
        }

        var canonicalRoot = Path.GetFullPath(rootPath);
        if (!string.IsNullOrWhiteSpace(webRootPath))
        {
            var canonicalWebRoot = EnsureTrailingSeparator(Path.GetFullPath(webRootPath));
            var rootWithSep = EnsureTrailingSeparator(canonicalRoot);
            if (rootWithSep.StartsWith(canonicalWebRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Workspace RootPath '{canonicalRoot}' must not be inside wwwroot '{canonicalWebRoot}'.");
            }
        }

        _rootPath = canonicalRoot;
        Directory.CreateDirectory(Path.Combine(_rootPath, "uploads"));
        Directory.CreateDirectory(Path.Combine(_rootPath, "processing"));
        Directory.CreateDirectory(Path.Combine(_rootPath, "quarantine"));
    }

    public string GetUploadSourcePath(string uploadId)
    {
        ValidateId(uploadId, nameof(uploadId));
        var dir = ResolveScopedDirectory("uploads", uploadId);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "source.bin");
    }

    public string GetProcessingOutputDirectory(string jobId)
    {
        ValidateId(jobId, nameof(jobId));
        var dir = Path.Combine(ResolveScopedDirectory("processing", jobId), "outputs");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string StageUploadForProcessing(string uploadId, string jobId)
    {
        ValidateId(uploadId, nameof(uploadId));
        ValidateId(jobId, nameof(jobId));

        var uploadDir = ResolveScopedDirectory("uploads", uploadId);
        var uploadSourcePath = Path.Combine(uploadDir, "source.bin");
        if (!File.Exists(uploadSourcePath))
        {
            throw new FileNotFoundException($"Upload source file '{uploadSourcePath}' does not exist.", uploadSourcePath);
        }

        var jobDir = ResolveScopedDirectory("processing", jobId);
        Directory.CreateDirectory(jobDir);
        var stagedPath = Path.Combine(jobDir, "source.bin");

        File.Move(uploadSourcePath, stagedPath, overwrite: false);

        if (Directory.Exists(uploadDir))
        {
            Directory.Delete(uploadDir, recursive: true);
        }

        return $"processing/{jobId}/source.bin";
    }

    public string GetProcessingAttemptOutputDirectory(string jobId, int attemptNumber)
    {
        ValidateId(jobId, nameof(jobId));
        if (attemptNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptNumber), "attemptNumber must be at least 1.");
        }

        var dir = Path.Combine(ResolveScopedDirectory("processing", jobId), "attempts", $"attempt-{attemptNumber}", "outputs");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string ResolveWorkspacePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException("Workspace relativePath must be a non-empty relative path.", nameof(relativePath));
        }

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Workspace relativePath '{relativePath}' must not contain '..'.", nameof(relativePath));
        }

        var rootWithSep = EnsureTrailingSeparator(_rootPath);
        var combined = Path.GetFullPath(Path.Combine(_rootPath, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Workspace path '{combined}' resolved outside '{rootWithSep}'.");
        }

        return combined;
    }

    public string GetQuarantinePayloadPath(string uploadId)
    {
        ValidateId(uploadId, nameof(uploadId));
        var dir = ResolveScopedDirectory("quarantine", uploadId);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "payload.bin");
    }

    public string MoveToQuarantine(string uploadId)
    {
        ValidateId(uploadId, nameof(uploadId));
        var uploadDir = ResolveScopedDirectory("uploads", uploadId);
        var sourcePath = Path.Combine(uploadDir, "source.bin");
        var quarantinePath = GetQuarantinePayloadPath(uploadId);

        if (File.Exists(sourcePath))
        {
            File.Move(sourcePath, quarantinePath, overwrite: true);
        }

        if (Directory.Exists(uploadDir))
        {
            Directory.Delete(uploadDir, recursive: true);
        }

        return quarantinePath;
    }

    public void CleanupUpload(string uploadId)
    {
        ValidateId(uploadId, nameof(uploadId));
        var dir = ResolveScopedDirectory("uploads", uploadId);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    public void CleanupProcessing(string jobId)
    {
        ValidateId(jobId, nameof(jobId));
        var dir = ResolveScopedDirectory("processing", jobId);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    public void CleanupProcessingAttempt(string jobId, int attemptNumber)
    {
        ValidateId(jobId, nameof(jobId));
        if (attemptNumber < 1)
        {
            return;
        }

        var attemptDir = Path.Combine(ResolveScopedDirectory("processing", jobId), "attempts", $"attempt-{attemptNumber}");
        if (Directory.Exists(attemptDir))
        {
            Directory.Delete(attemptDir, recursive: true);
        }
    }

    private string ResolveScopedDirectory(string area, string id)
    {
        var areaRoot = EnsureTrailingSeparator(Path.GetFullPath(Path.Combine(_rootPath, area)));
        var combined = Path.GetFullPath(Path.Combine(areaRoot, id));
        if (!EnsureTrailingSeparator(combined).StartsWith(areaRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Workspace path '{combined}' resolved outside '{areaRoot}'.");
        }

        return combined;
    }

    private static string ResolveConfiguredRoot(string configured, string contentRootPath)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new ArgumentException("Workspace:RootPath must not be empty.", nameof(configured));
        }

        return Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(contentRootPath, configured);
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static void ValidateId(string id, string paramName)
    {
        if (string.IsNullOrWhiteSpace(id) || !SafeIdRegex().IsMatch(id))
        {
            throw new ArgumentException($"Invalid workspace identifier '{id}'.", paramName);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex SafeIdRegex();
}
