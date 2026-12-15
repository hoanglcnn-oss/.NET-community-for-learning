namespace CrmCommunity.Web.Options;

public enum DocumentProcessingPolicy
{
    Preserve = 0,
    Lossless = 1,
    Balanced = 2
}

public sealed class DocumentProcessingOptions
{
    public const string SectionName = "DocumentProcessing";
    public const string PreserveProfileId = "doc-pdf-preserve-v1";
    public const string LosslessProfileId = "doc-pdf-lossless-v1";
    public const string BalancedProfileId = "doc-pdf-balanced-v1";
    public const string DefaultProfileVersion = "1";

    public string ProfileId { get; set; } = LosslessProfileId;
    public string ProfileVersion { get; set; } = DefaultProfileVersion;

    // Configurable executable paths (DOC-D01: never hardcode OS-specific paths)
    public string QpdfExecutablePath { get; set; } = "qpdf";
    public string GhostscriptExecutablePath { get; set; } = "gswin64c";

    // Enforced PoC limits (DOC-D04)
    public long MaxDocumentSizeBytes { get; set; } = 50L * 1024 * 1024;
    public int MaxPages { get; set; } = 500;
    public int QpdfTimeoutSeconds { get; set; } = 30;
    public int GhostscriptTimeoutSeconds { get; set; } = 60;
    public int MaxConcurrentJobs { get; set; } = 2;
    public long MaxTempWorkspaceBytes { get; set; } = 150L * 1024 * 1024;
    public int MaxQpdfJsonOutputBytes { get; set; } = 32 * 1024 * 1024;
    public int MaxSubprocessLogBytes { get; set; } = 256 * 1024;
    public int WorkspacePollIntervalMs { get; set; } = 50;

    public static DocumentProcessingPolicy ResolvePolicy(string? profileId)
    {
        if (string.Equals(profileId, PreserveProfileId, StringComparison.Ordinal))
        {
            return DocumentProcessingPolicy.Preserve;
        }

        if (string.Equals(profileId, LosslessProfileId, StringComparison.Ordinal))
        {
            return DocumentProcessingPolicy.Lossless;
        }

        if (string.Equals(profileId, BalancedProfileId, StringComparison.Ordinal))
        {
            return DocumentProcessingPolicy.Balanced;
        }

        throw new ArgumentException(
            $"Unsupported document processing profile '{profileId}'. Allowed values: '{PreserveProfileId}', '{LosslessProfileId}', '{BalancedProfileId}'.",
            nameof(profileId));
    }
}
