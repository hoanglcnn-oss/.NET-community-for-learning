using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.Image;

public sealed record ImageUploadRequest(
    Stream Content,
    string FileName,
    string OwnerModule,
    string OwnerScope,
    string ContextId,
    string ContextUnit,
    string? ProfileIdOverride = null,
    string? ProfileVersionOverride = null);

public enum ImageUploadOutcome
{
    PublishedNew,
    ReusedReady,
    RestoredFromPendingDeletion,
    AlreadyPending,
    RejectedIngest,
    RejectedNotImage,
    RejectedInvalidImage,
    FailedStorageOrPublish
}

public sealed record PublishedImageVariant(
    string Role,
    string ObjectKey,
    int Width,
    int Height,
    long SizeBytes,
    string ContentType,
    string OutputHashSha256,
    ImageRoleFlags CoveredRoles = ImageRoleFlags.None);

public sealed record ImageUploadResult(
    ImageUploadOutcome Outcome,
    Guid? ResourceId,
    Guid? AttachmentId,
    string? SourceSha256,
    long SourceSizeBytes,
    IReadOnlyList<PublishedImageVariant> Variants,
    string? Detail = null);

public sealed class ImageUploadPipelineService
{
    private readonly UploadIngestService _ingestService;
    private readonly LocalWorkspaceManager _workspace;
    private readonly ResourceRegistryService _registry;
    private readonly ResourceObjectRegistryService _objectRegistry;
    private readonly IImageProcessor _imageProcessor;
    private readonly ObjectKeyBuilder _keyBuilder;
    private readonly IObjectStorageAdapter _storage;
    private readonly ImageProcessingOptions _imageOptions;
    private readonly ILogger<ImageUploadPipelineService> _logger;

    public ImageUploadPipelineService(
        UploadIngestService ingestService,
        LocalWorkspaceManager workspace,
        ResourceRegistryService registry,
        ResourceObjectRegistryService objectRegistry,
        IImageProcessor imageProcessor,
        ObjectKeyBuilder keyBuilder,
        IObjectStorageAdapter storage,
        IOptions<ImageProcessingOptions> imageOptions,
        ILogger<ImageUploadPipelineService> logger)
    {
        _ingestService = ingestService;
        _workspace = workspace;
        _registry = registry;
        _objectRegistry = objectRegistry;
        _imageProcessor = imageProcessor;
        _keyBuilder = keyBuilder;
        _storage = storage;
        _imageOptions = imageOptions.Value;
        _logger = logger;
    }

    public async Task<ImageUploadResult> UploadAsync(
        ImageUploadRequest request,
        CancellationToken ct = default)
    {
        // Shared ingestion chịu trách nhiệm staging, nhận diện loại file theo nội dung,
        // giới hạn kích thước và quét malware.
        var ingest = await _ingestService.IngestAsync(request.Content, ct);
        // Ingestion đã cleanup hoặc quarantine dữ liệu bị reject; mọi kết quả khác Accepted
        // được map trực tiếp thành reject ingestion.
        if (ingest.Status != UploadIngestStatus.Accepted)
        {
            return new ImageUploadResult(
                ImageUploadOutcome.RejectedIngest,
                ResourceId: null,
                AttachmentId: null,
                SourceSha256: ingest.SourceSha256,
                SourceSizeBytes: ingest.SizeBytes,
                Variants: [],
                Detail: ingest.Detail ?? ingest.Status.ToString());
        }

        string? jobId = null;

        try
        {
            // Shared ingestion không gắn với một resource type cụ thể; validation riêng
            // của pipeline bắt đầu tại đây bằng việc yêu cầu detected type phải là image.
            if (ingest.DetectedType?.ResourceType != ResourceObjectType.Images)
            {
                return new ImageUploadResult(
                    ImageUploadOutcome.RejectedNotImage,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Variants: [],
                    Detail: $"Detected type '{ingest.DetectedType?.ResourceType}' is not an image.");
            }

            var profileId = string.IsNullOrWhiteSpace(request.ProfileIdOverride)
                ? _imageOptions.ProfileId
                : request.ProfileIdOverride;
            var profileVersion = string.IsNullOrWhiteSpace(request.ProfileVersionOverride)
                ? _imageOptions.ProfileVersion
                : request.ProfileVersionOverride;

            ImageProcessingStrategy strategy;
            try
            {
                strategy = ImageProcessingOptions.ResolveStrategy(profileId);
            }
            catch (ArgumentException ex)
            {
                return new ImageUploadResult(
                    ImageUploadOutcome.RejectedInvalidImage,
                    ResourceId: null,
                    AttachmentId: null,
                    ingest.SourceSha256,
                    ingest.SizeBytes,
                    Variants: [],
                    Detail: ex.Message);
            }

            var reserve = await _registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                OwnerModule: request.OwnerModule,
                OwnerScope: request.OwnerScope,
                ResourceType: ResourceObjectType.Images,
                SourceHash: ingest.SourceSha256!,
                SourceSizeBytes: ingest.SizeBytes,
                ProfileId: profileId,
                ProfileVersion: profileVersion,
                ContextId: request.ContextId,
                ContextUnit: request.ContextUnit,
                FileName: request.FileName), ct);

            switch (reserve.Outcome)
            {
                case ReservationOutcome.ReusedReady:
                    return new ImageUploadResult(
                        ImageUploadOutcome.ReusedReady,
                        reserve.ResourceId,
                        reserve.AttachmentId,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        Variants: [],
                        Detail: "Reused existing Ready resource.");

                case ReservationOutcome.RestoredFromPendingDeletion:
                    return new ImageUploadResult(
                        ImageUploadOutcome.RestoredFromPendingDeletion,
                        reserve.ResourceId,
                        reserve.AttachmentId,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        Variants: [],
                        Detail: "Restored existing PendingDeletion resource to Ready.");

                case ReservationOutcome.AlreadyPending:
                    return new ImageUploadResult(
                        ImageUploadOutcome.AlreadyPending,
                        reserve.ResourceId,
                        AttachmentId: null,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        Variants: [],
                        Detail: "Resource is currently Pending processing by another request.");
            }

            jobId = reserve.ResourceId.ToString("N");
            try
            {
                var outputDir = _workspace.GetProcessingOutputDirectory(jobId);

                var processed = strategy == ImageProcessingStrategy.Fixed
                    ? await _imageProcessor.ProcessAsync(ingest.SourcePath!, outputDir, ct)
                    : await _imageProcessor.ProcessAsync(ingest.SourcePath!, outputDir, strategy, ct);
                if (!processed.IsSuccess)
                {
                    await _registry.MarkFailedIfStillPendingAsync(reserve.ResourceId, CancellationToken.None);
                    return new ImageUploadResult(
                        ImageUploadOutcome.RejectedInvalidImage,
                        reserve.ResourceId,
                        AttachmentId: null,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        Variants: [],
                        Detail: processed.FailureReason ?? "Image structural validation failed.");
                }

                var keyedVariants = processed.Variants.Select(v =>
                {
                    var covered = v.CoveredRoles;
                    if (covered == ImageRoleFlags.None && ImageRoleFlagsExtensions.TryParseLogicalRole(v.Role, out var parsedFlag))
                    {
                        covered = parsedFlag;
                    }

                    return new
                    {
                        Variant = v,
                        CoveredRoles = covered,
                        ObjectKey = _keyBuilder.BuildKey(
                            request.OwnerModule,
                            request.OwnerScope,
                            ResourceObjectType.Images,
                            jobId,
                            v.ObjectPath)
                    };
                }).ToList();

                var expectedObjects = keyedVariants.Select(x => new ExpectedResourceObject(
                    ObjectKey: x.ObjectKey,
                    Role: x.Variant.Role,
                    ContentType: x.Variant.ContentType,
                    IsRequired: x.Variant.IsRequired,
                    ImageRoles: x.CoveredRoles,
                    Width: x.Variant.Width,
                    Height: x.Variant.Height));

                // Persist expected inventory before any S3 PUT for partial-write recovery.
                await _objectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, expectedObjects, ct);

                var published = new List<PublishedImageVariant>(keyedVariants.Count);

                foreach (var item in keyedVariants)
                {
                    var v = item.Variant;
                    await using (var fs = File.OpenRead(v.LocalFilePath))
                    {
                        await _storage.PutObjectAsync(item.ObjectKey, fs, v.ContentType, ct);
                    }

                    await _objectRegistry.MarkObjectStoredAsync(
                        reserve.ResourceId,
                        item.ObjectKey,
                        v.SizeBytes,
                        v.OutputHashSha256,
                        ct);

                    var head = await _storage.HeadObjectAsync(item.ObjectKey, ct);
                    if (head is null || head.ContentLength != v.SizeBytes)
                    {
                        throw new InvalidOperationException(
                            $"S3 HEAD verification failed for '{item.ObjectKey}' (expected {v.SizeBytes}, got {head?.ContentLength.ToString() ?? "null"}).");
                    }

                    await _objectRegistry.MarkObjectVerifiedAsync(reserve.ResourceId, item.ObjectKey, ct);

                    published.Add(new PublishedImageVariant(
                        v.Role,
                        item.ObjectKey,
                        v.Width,
                        v.Height,
                        v.SizeBytes,
                        v.ContentType,
                        v.OutputHashSha256,
                        item.CoveredRoles));
                }

                var expectedRequiredCount = keyedVariants.Count(x => x.Variant.IsRequired);
                var attachmentId = await _registry.MarkReadyAsync(
                    reserve.ResourceId,
                    request.ContextId,
                    request.ContextUnit,
                    request.FileName,
                    expectedRequiredCount,
                    ct);

                return new ImageUploadResult(
                    ImageUploadOutcome.PublishedNew,
                    reserve.ResourceId,
                    attachmentId,
                    ingest.SourceSha256,
                    ingest.SizeBytes,
                    published);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Image upload processing/storage failed for Resource {ResourceId}.", reserve.ResourceId);
                await _registry.MarkFailedIfStillPendingAsync(reserve.ResourceId, CancellationToken.None);
                return new ImageUploadResult(
                    ImageUploadOutcome.FailedStorageOrPublish,
                    reserve.ResourceId,
                    AttachmentId: null,
                    ingest.SourceSha256,
                    ingest.SizeBytes,
                    Variants: [],
                    Detail: ex.Message);
            }
        }
        finally
        {
            CleanupWorkspaceBestEffort(ingest.UploadId, jobId);
        }
    }

    private void CleanupWorkspaceBestEffort(string uploadId, string? jobId)
    {
        try
        {
            _workspace.CleanupUpload(uploadId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cleanup upload workspace '{UploadId}'.", uploadId);
        }

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            try
            {
                _workspace.CleanupProcessing(jobId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup processing workspace '{JobId}'.", jobId);
            }
        }
    }
}
