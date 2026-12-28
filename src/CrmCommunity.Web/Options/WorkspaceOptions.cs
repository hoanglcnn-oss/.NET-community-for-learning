namespace CrmCommunity.Web.Options;

public sealed class WorkspaceOptions
{
    public const string SectionName = "Workspace";

    public string RootPath { get; set; } = "workspace-data";
    public long MaxImageSizeBytes { get; set; } = 20 * 1024 * 1024;
    public long MaxDocumentSizeBytes { get; set; } = 50 * 1024 * 1024;
    public long MaxVideoSizeBytes { get; set; } = 100 * 1024 * 1024;
    public long MaxAudioSizeBytes { get; set; } = 25 * 1024 * 1024;
    public long MaxUploadSizeBytes { get; set; } = 100 * 1024 * 1024;
}
