using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.Document;

public sealed record DocumentUploadRequest(
    Stream Content,
    string FileName,
    string OwnerModule,
    string OwnerScope,
    string ContextId,
    string ContextUnit,
    string? ProfileIdOverride = null,
    string? ProfileVersionOverride = null);

public enum DocumentUploadOutcome
{
    PublishedNew,
    ReusedReady,
    RestoredFromPendingDeletion,
    AlreadyPending,
    RejectedIngest,
    RejectedNotDocument,
    RejectedInvalidDocument,
    FailedStorageOrPublish
}

public sealed record PublishedDocumentObject(
    string Role,
    string ObjectKey,
    long SizeBytes,
    string ContentType,
    string OutputHashSha256,
    int PageCount,
    PdfClassification Classification,
    bool IsPreserved,
    bool OptimizationSubprocessExecuted);

public sealed record DocumentUploadResult(
    DocumentUploadOutcome Outcome,
    Guid? ResourceId,
    Guid? AttachmentId,
    string? SourceSha256,
    long SourceSizeBytes,
    PublishedDocumentObject? CanonicalObject,
    PdfStructuralInspection? Inspection = null,
    string? Detail = null);

public sealed class DocumentUploadPipelineService
{
    private const string CanonicalRole = "canonical";
    private const string CanonicalObjectPath = "final.pdf";
    private const string PdfContentType = "application/pdf";

    private readonly UploadIngestService _ingestService;
    private readonly LocalWorkspaceManager _workspace;
    private readonly ResourceRegistryService _registry;
    private readonly ResourceObjectRegistryService _objectRegistry;
    private readonly IDocumentProcessor _documentProcessor;
    private readonly ObjectKeyBuilder _keyBuilder;
    private readonly IObjectStorageAdapter _storage;
    private readonly DocumentProcessingOptions _documentOptions;
    private readonly ILogger<DocumentUploadPipelineService> _logger;

    public DocumentUploadPipelineService(
        UploadIngestService ingestService,
        LocalWorkspaceManager workspace,
        ResourceRegistryService registry,
        ResourceObjectRegistryService objectRegistry,
        IDocumentProcessor documentProcessor,
        ObjectKeyBuilder keyBuilder,
        IObjectStorageAdapter storage,
        IOptions<DocumentProcessingOptions> documentOptions,
        ILogger<DocumentUploadPipelineService> logger)
    {
        _ingestService = ingestService;
        _workspace = workspace;
        _registry = registry;
        _objectRegistry = objectRegistry;
        _documentProcessor = documentProcessor;
        _keyBuilder = keyBuilder;
        _storage = storage;
        _documentOptions = documentOptions.Value;
        _logger = logger;
    }

    public async Task<DocumentUploadResult> UploadAsync(
        DocumentUploadRequest request,
        CancellationToken ct = default)
    {
        var ingest = await _ingestService.IngestAsync(request.Content, ct);
        if (ingest.Status != UploadIngestStatus.Accepted)
        {
            return new DocumentUploadResult(
                DocumentUploadOutcome.RejectedIngest,
                ResourceId: null,
                AttachmentId: null,
                SourceSha256: ingest.SourceSha256,
                SourceSizeBytes: ingest.SizeBytes,
                CanonicalObject: null,
                Detail: ingest.Detail ?? ingest.Status.ToString());
        }

        string? jobId = null;

        try
        {
            if (ingest.DetectedType?.ResourceType != ResourceObjectType.Documents)
            {
                return new DocumentUploadResult(
                    DocumentUploadOutcome.RejectedNotDocument,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    CanonicalObject: null,
                    Detail: $"Detected type '{ingest.DetectedType?.ResourceType}' is not a document.");
            }

            if (ingest.SizeBytes > _documentOptions.MaxDocumentSizeBytes)
            {
                return new DocumentUploadResult(
                    DocumentUploadOutcome.RejectedIngest,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    CanonicalObject: null,
                    Detail: $"Document payload ({ingest.SizeBytes} bytes) exceeded MaxDocumentSizeBytes ({_documentOptions.MaxDocumentSizeBytes} bytes).");
            }

            var profileId = string.IsNullOrWhiteSpace(request.ProfileIdOverride)
                ? _documentOptions.ProfileId
                : request.ProfileIdOverride;
            var profileVersion = string.IsNullOrWhiteSpace(request.ProfileVersionOverride)
                ? _documentOptions.ProfileVersion
                : request.ProfileVersionOverride;

            DocumentProcessingPolicy policy;
            try
            {
                policy = DocumentProcessingOptions.ResolvePolicy(profileId);
            }
            catch (ArgumentException ex)
            {
                return new DocumentUploadResult(
                    DocumentUploadOutcome.RejectedInvalidDocument,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    CanonicalObject: null,
                    Detail: ex.Message);
            }

            // Structural inspection and security gates must complete before reserving or reusing any resource.
            var inspection = await _documentProcessor.InspectAsync(ingest.SourcePath!, ct);
            if (!inspection.IsValid)
            {
                return new DocumentUploadResult(
                    DocumentUploadOutcome.RejectedInvalidDocument,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    CanonicalObject: null,
                    Inspection: inspection,
                    Detail: inspection.Detail ?? "PDF structural or security validation failed.");
            }

            if (inspection.PageCount <= 0 || inspection.PageCount > _documentOptions.MaxPages)
            {
                return new DocumentUploadResult(
                    DocumentUploadOutcome.RejectedInvalidDocument,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    CanonicalObject: null,
                    Inspection: inspection,
                    Detail: $"PDF page count ({inspection.PageCount}) is outside allowed bounds (1..{_documentOptions.MaxPages}).");
            }

            var reserve = await _registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                OwnerModule: request.OwnerModule,
                OwnerScope: request.OwnerScope,
                ResourceType: ResourceObjectType.Documents,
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
                    return new DocumentUploadResult(
                        DocumentUploadOutcome.ReusedReady,
                        reserve.ResourceId,
                        reserve.AttachmentId,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        CanonicalObject: null,
                        Inspection: inspection,
                        Detail: "Reused existing Ready document resource.");

                case ReservationOutcome.RestoredFromPendingDeletion:
                    return new DocumentUploadResult(
                        DocumentUploadOutcome.RestoredFromPendingDeletion,
                        reserve.ResourceId,
                        reserve.AttachmentId,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        CanonicalObject: null,
                        Inspection: inspection,
                        Detail: "Restored existing PendingDeletion document resource to Ready.");

                case ReservationOutcome.AlreadyPending:
                    return new DocumentUploadResult(
                        DocumentUploadOutcome.AlreadyPending,
                        reserve.ResourceId,
                        AttachmentId: null,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        CanonicalObject: null,
                        Inspection: inspection,
                        Detail: "Document resource is currently Pending processing by another request.");
            }

            jobId = reserve.ResourceId.ToString("N");
            try
            {
                var outputDir = _workspace.GetProcessingOutputDirectory(jobId);
                var processed = await _documentProcessor.ProcessAsync(ingest.SourcePath!, outputDir, policy, ct);
                if (!processed.IsSuccess || string.IsNullOrWhiteSpace(processed.OutputFilePath))
                {
                    await _registry.MarkFailedIfStillPendingAsync(reserve.ResourceId, CancellationToken.None);
                    return new DocumentUploadResult(
                        DocumentUploadOutcome.RejectedInvalidDocument,
                        reserve.ResourceId,
                        AttachmentId: null,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        CanonicalObject: null,
                        Inspection: processed.Inspection,
                        Detail: processed.FailureReason ?? "PDF processing failed.");
                }

                var objectKey = _keyBuilder.BuildKey(
                    request.OwnerModule,
                    request.OwnerScope,
                    ResourceObjectType.Documents,
                    jobId,
                    CanonicalObjectPath);

                var expectedObject = new ExpectedResourceObject(
                    ObjectKey: objectKey,
                    Role: CanonicalRole,
                    ContentType: PdfContentType,
                    IsRequired: true,
                    ImageRoles: null,
                    Width: null,
                    Height: null);

                // Persist expected inventory before any S3 PUT for partial-write recovery.
                await _objectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, [expectedObject], ct);

                await using (var fs = File.OpenRead(processed.OutputFilePath))
                {
                    await _storage.PutObjectAsync(objectKey, fs, PdfContentType, ct);
                }

                await _objectRegistry.MarkObjectStoredAsync(
                    reserve.ResourceId,
                    objectKey,
                    processed.OutputSizeBytes,
                    processed.OutputHashSha256!,
                    ct);

                var head = await _storage.HeadObjectAsync(objectKey, ct);
                if (head is null || head.ContentLength != processed.OutputSizeBytes)
                {
                    throw new InvalidOperationException(
                        $"S3 HEAD verification failed for '{objectKey}' (expected {processed.OutputSizeBytes}, got {head?.ContentLength.ToString() ?? "null"}).");
                }

                await _objectRegistry.MarkObjectVerifiedAsync(reserve.ResourceId, objectKey, ct);

                var attachmentId = await _registry.MarkReadyAsync(
                    reserve.ResourceId,
                    request.ContextId,
                    request.ContextUnit,
                    request.FileName,
                    expectedRequiredCount: 1,
                    ct);

                var canonicalObject = new PublishedDocumentObject(
                    CanonicalRole,
                    objectKey,
                    processed.OutputSizeBytes,
                    PdfContentType,
                    processed.OutputHashSha256!,
                    processed.PageCount,
                    processed.Classification,
                    processed.IsPreserved,
                    processed.OptimizationSubprocessExecuted);

                return new DocumentUploadResult(
                    DocumentUploadOutcome.PublishedNew,
                    reserve.ResourceId,
                    attachmentId,
                    ingest.SourceSha256,
                    ingest.SizeBytes,
                    canonicalObject,
                    processed.Inspection,
                    processed.DecisionReason);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Document upload processing/storage failed for Resource {ResourceId}.", reserve.ResourceId);
                await _registry.MarkFailedIfStillPendingAsync(reserve.ResourceId, CancellationToken.None);
                return new DocumentUploadResult(
                    DocumentUploadOutcome.FailedStorageOrPublish,
                    reserve.ResourceId,
                    AttachmentId: null,
                    ingest.SourceSha256,
                    ingest.SizeBytes,
                    CanonicalObject: null,
                    Inspection: inspection,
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
