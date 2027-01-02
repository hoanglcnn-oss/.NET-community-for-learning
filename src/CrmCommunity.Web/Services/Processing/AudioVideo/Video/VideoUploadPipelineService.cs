using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Video;

public sealed record VideoUploadRequest(
    Stream Content,
    string FileName,
    string OwnerModule,
    string OwnerScope,
    string ContextId,
    string ContextUnit,
    string? CreatedByUserId = null,
    string? ProfileIdOverride = null,
    string? ProfileVersionOverride = null);

public enum VideoUploadOutcome
{
    QueuedNew,
    ReusedReady,
    RestoredFromPendingDeletion,
    AlreadyPending,
    RejectedIngest,
    RejectedNotVideo,
    RejectedInvalidVideo,
    FailedReservation
}

public sealed record VideoUploadResult(
    VideoUploadOutcome Outcome,
    Guid? ResourceId,
    Guid? AttachmentId,
    Guid? JobId,
    string? SourceSha256,
    long SourceSizeBytes,
    VideoInspectionResult? Inspection = null,
    string? Detail = null);

public sealed class VideoUploadPipelineService
{
    public const string VideoJobType = "video-hls-transcode";

    private readonly UploadIngestService _ingestService;
    private readonly LocalWorkspaceManager _workspace;
    private readonly ResourceRegistryService _registry;
    private readonly VideoJobRegistryService _videoJobs;
    private readonly IVideoInspector _videoInspector;
    private readonly VideoProcessingOptions _videoOptions;
    private readonly ILogger<VideoUploadPipelineService> _logger;
    private readonly Func<Guid, CancellationToken, Task<bool>> _jobExistsProbe;

    public VideoUploadPipelineService(
        UploadIngestService ingestService,
        LocalWorkspaceManager workspace,
        ResourceRegistryService registry,
        VideoJobRegistryService videoJobs,
        IVideoInspector videoInspector,
        IOptions<VideoProcessingOptions> videoOptions,
        ILogger<VideoUploadPipelineService> logger)
        : this(ingestService, workspace, registry, videoJobs, videoInspector, videoOptions, logger, null)
    {
    }

    internal VideoUploadPipelineService(
        UploadIngestService ingestService,
        LocalWorkspaceManager workspace,
        ResourceRegistryService registry,
        VideoJobRegistryService videoJobs,
        IVideoInspector videoInspector,
        IOptions<VideoProcessingOptions> videoOptions,
        ILogger<VideoUploadPipelineService> logger,
        Func<Guid, CancellationToken, Task<bool>>? jobExistsProbeOverride)
    {
        _ingestService = ingestService;
        _workspace = workspace;
        _registry = registry;
        _videoJobs = videoJobs;
        _videoInspector = videoInspector;
        _videoOptions = videoOptions.Value;
        _logger = logger;
        _jobExistsProbe = jobExistsProbeOverride ?? ((jobId, token) => _videoJobs.JobExistsAsync(jobId, token));
    }

    public async Task<VideoUploadResult> UploadAsync(
        VideoUploadRequest request,
        CancellationToken ct = default)
    {
        var ingest = await _ingestService.IngestAsync(request.Content, ct);
        if (ingest.Status != UploadIngestStatus.Accepted)
        {
            _logger.LogWarning(
                "Video upload rejected at ingest stage: status={IngestStatus}, sha256={Sha256}, sizeBytes={SizeBytes}, detail={Detail}",
                ingest.Status,
                ingest.SourceSha256,
                ingest.SizeBytes,
                ingest.Detail);

            return new VideoUploadResult(
                VideoUploadOutcome.RejectedIngest,
                ResourceId: null,
                AttachmentId: null,
                JobId: null,
                SourceSha256: ingest.SourceSha256,
                SourceSizeBytes: ingest.SizeBytes,
                Detail: SanitizeIngestFailure(ingest.Status));
        }

        string? stagedJobKey = null;
        var keepStagedSource = false;

        try
        {
            if (ingest.DetectedType?.ResourceType != ResourceObjectType.Videos)
            {
                return new VideoUploadResult(
                    VideoUploadOutcome.RejectedNotVideo,
                    ResourceId: null,
                    AttachmentId: null,
                    JobId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: $"Detected type '{ingest.DetectedType?.ResourceType}' is not a video.");
            }

            if (ingest.SizeBytes > _videoOptions.MaxVideoSizeBytes)
            {
                _logger.LogWarning(
                    "Video upload rejected: sizeBytes={SizeBytes} exceeded MaxVideoSizeBytes={MaxVideoSizeBytes}.",
                    ingest.SizeBytes,
                    _videoOptions.MaxVideoSizeBytes);

                return new VideoUploadResult(
                    VideoUploadOutcome.RejectedIngest,
                    ResourceId: null,
                    AttachmentId: null,
                    JobId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: "Video file exceeds the maximum allowed size.");
            }

            var profileId = string.IsNullOrWhiteSpace(request.ProfileIdOverride)
                ? _videoOptions.ProfileId
                : request.ProfileIdOverride.Trim();
            var profileVersion = string.IsNullOrWhiteSpace(request.ProfileVersionOverride)
                ? _videoOptions.ProfileVersion
                : request.ProfileVersionOverride.Trim();

            if (!string.Equals(profileId, VideoProcessingOptions.DefaultProfileId, StringComparison.Ordinal) ||
                !string.Equals(profileVersion, VideoProcessingOptions.DefaultProfileVersion, StringComparison.Ordinal))
            {
                return new VideoUploadResult(
                    VideoUploadOutcome.RejectedInvalidVideo,
                    ResourceId: null,
                    AttachmentId: null,
                    JobId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: $"Unsupported video processing profile '{profileId}' v'{profileVersion}'.");
            }

            // Structural inspection and bounds checks must complete BEFORE any dedup lookup or reservation.
            var inspection = await _videoInspector.InspectAsync(ingest.SourcePath!, ct);
            if (!inspection.IsValid)
            {
                _logger.LogWarning(
                    "Video upload rejected at inspection stage: reason={FailureReason}, sha256={Sha256}, detail={Detail}",
                    inspection.FailureReason,
                    ingest.SourceSha256,
                    inspection.Detail);

                return new VideoUploadResult(
                    VideoUploadOutcome.RejectedInvalidVideo,
                    ResourceId: null,
                    AttachmentId: null,
                    JobId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Inspection: inspection,
                    Detail: SanitizeInspectionFailure(inspection.FailureReason));
            }

            var candidateJobId = Guid.NewGuid();
            stagedJobKey = candidateJobId.ToString("N");
            var relativeWorkspacePath = _workspace.StageUploadForProcessing(ingest.UploadId, stagedJobKey);

            ReserveAsyncJobResult reserve;
            try
            {
                reserve = await _registry.ReserveVideoOrReuseAsync(
                    new ReserveResourceRequest(
                        OwnerModule: request.OwnerModule,
                        OwnerScope: request.OwnerScope,
                        ResourceType: ResourceObjectType.Videos,
                        SourceHash: ingest.SourceSha256!,
                        SourceSizeBytes: ingest.SizeBytes,
                        ProfileId: profileId,
                        ProfileVersion: profileVersion,
                        ContextId: request.ContextId,
                        ContextUnit: request.ContextUnit,
                        FileName: request.FileName),
                    candidateJobId,
                    VideoJobType,
                    relativeWorkspacePath,
                    request.CreatedByUserId,
                    ct);
            }
            catch (Exception ex)
            {
                // Review Condition #3: Unknown SQL commit outcome -> probe job existence before touching staged source.
                // Only delete staged source if we can positively confirm the job was NOT committed.
                var keepForReconciliation = true;
                try
                {
                    using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var exists = await _jobExistsProbe(candidateJobId, probeCts.Token);
                    keepForReconciliation = exists;
                }
                catch (Exception probeEx)
                {
                    _logger.LogWarning(
                        probeEx,
                        "Unable to verify SQL commit outcome for video job {JobId}; retaining staged source '{RelativePath}' for reconciliation.",
                        candidateJobId,
                        relativeWorkspacePath);
                    keepForReconciliation = true;
                }

                keepStagedSource = keepForReconciliation;

                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                {
                    throw;
                }

                _logger.LogError(
                    ex,
                    "Video reservation failed for SHA-256 {Sha256} (job {JobId}, keepStagedSource={KeepStaged}).",
                    ingest.SourceSha256,
                    candidateJobId,
                    keepStagedSource);

                return new VideoUploadResult(
                    VideoUploadOutcome.FailedReservation,
                    ResourceId: null,
                    AttachmentId: null,
                    JobId: keepStagedSource ? candidateJobId : null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Inspection: inspection,
                    Detail: "Failed to reserve video resource and queue processing job.");
            }

            switch (reserve.Outcome)
            {
                case ReservationOutcome.ReservedNew:
                    keepStagedSource = true;
                    return new VideoUploadResult(
                        VideoUploadOutcome.QueuedNew,
                        reserve.ResourceId,
                        AttachmentId: null,
                        JobId: reserve.JobId,
                        SourceSha256: ingest.SourceSha256,
                        SourceSizeBytes: ingest.SizeBytes,
                        Inspection: inspection,
                        Detail: "Video accepted and queued for background transcoding.");

                case ReservationOutcome.ReusedReady:
                    return new VideoUploadResult(
                        VideoUploadOutcome.ReusedReady,
                        reserve.ResourceId,
                        reserve.AttachmentId,
                        JobId: null,
                        SourceSha256: ingest.SourceSha256,
                        SourceSizeBytes: ingest.SizeBytes,
                        Inspection: inspection,
                        Detail: "Reused existing Ready video resource.");

                case ReservationOutcome.RestoredFromPendingDeletion:
                    return new VideoUploadResult(
                        VideoUploadOutcome.RestoredFromPendingDeletion,
                        reserve.ResourceId,
                        reserve.AttachmentId,
                        JobId: null,
                        SourceSha256: ingest.SourceSha256,
                        SourceSizeBytes: ingest.SizeBytes,
                        Inspection: inspection,
                        Detail: "Restored existing PendingDeletion video resource to Ready.");

                case ReservationOutcome.AlreadyPending:
                    return new VideoUploadResult(
                        VideoUploadOutcome.AlreadyPending,
                        reserve.ResourceId,
                        AttachmentId: null,
                        JobId: reserve.JobId,
                        SourceSha256: ingest.SourceSha256,
                        SourceSizeBytes: ingest.SizeBytes,
                        Inspection: inspection,
                        Detail: "Video resource is currently Pending processing by another job.");

                default:
                    return new VideoUploadResult(
                        VideoUploadOutcome.FailedReservation,
                        reserve.ResourceId,
                        AttachmentId: null,
                        JobId: null,
                        SourceSha256: ingest.SourceSha256,
                        SourceSizeBytes: ingest.SizeBytes,
                        Inspection: inspection,
                        Detail: $"Unexpected reservation outcome '{reserve.Outcome}'.");
            }
        }
        finally
        {
            _workspace.CleanupUpload(ingest.UploadId);
            if (!keepStagedSource && stagedJobKey is not null)
            {
                _workspace.CleanupProcessing(stagedJobKey);
            }
        }
    }

    private static string SanitizeIngestFailure(UploadIngestStatus status) => status switch
    {
        UploadIngestStatus.RejectedEmpty => "Uploaded file is empty.",
        UploadIngestStatus.RejectedTooLarge => "Video file exceeds the maximum allowed size.",
        UploadIngestStatus.RejectedUnsupportedType => "Unsupported or unrecognized file format.",
        UploadIngestStatus.RejectedMalwareDetected => "File rejected by malware scan.",
        UploadIngestStatus.RejectedScannerUnavailable => "Malware scanning service is currently unavailable.",
        _ => "Video upload was rejected."
    };

    private static string SanitizeInspectionFailure(VideoInspectionFailureReason reason) => reason switch
    {
        VideoInspectionFailureReason.FileTooLarge => "Video file exceeds the maximum allowed size.",
        VideoInspectionFailureReason.NoVideoStream => "File does not contain a valid video stream.",
        VideoInspectionFailureReason.ResolutionTooLarge => "Video resolution exceeds maximum allowed dimensions.",
        VideoInspectionFailureReason.DurationTooLong => "Video duration exceeds maximum allowed limit.",
        VideoInspectionFailureReason.ProbeTimeout => "Video inspection timed out.",
        _ => "Video file is invalid or corrupted."
    };
}
