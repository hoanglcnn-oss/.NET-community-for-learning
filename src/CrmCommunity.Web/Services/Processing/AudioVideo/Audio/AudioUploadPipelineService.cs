using System.Security.Cryptography;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.AudioVideo.Transcription;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Audio;

public sealed record AudioUploadRequest(
    Stream Content,
    string FileName,
    string OwnerModule,
    string OwnerScope,
    string ContextId,
    string ContextUnit,
    string? ProfileIdOverride = null,
    string? ProfileVersionOverride = null,
    AudioInputMode InputMode = AudioInputMode.Audio);

public enum AudioUploadOutcome
{
    PublishedNew,
    ReusedReady,
    RestoredFromPendingDeletion,
    AlreadyPending,
    RejectedIngest,
    RejectedNotAudio,
    RejectedInvalidAudio,
    FailedStorageOrPublish
}

public sealed record PublishedAudioObject(
    string Role,
    string ObjectKey,
    long SizeBytes,
    string ContentType,
    string OutputHashSha256,
    double DurationSeconds,
    AudioObjectMetadata Metadata);

public sealed record AudioUploadResult(
    AudioUploadOutcome Outcome,
    Guid? ResourceId,
    Guid? AttachmentId,
    string? SourceSha256,
    long SourceSizeBytes,
    PublishedAudioObject? CanonicalObject = null,
    AudioInspectionResult? Inspection = null,
    string? Detail = null);

public sealed class AudioUploadPipelineService
{
    private const string CanonicalRole = "canonical";
    private const string CanonicalContentType = "audio/webm";

    private readonly UploadIngestService _ingestService;
    private readonly LocalWorkspaceManager _workspace;
    private readonly ResourceRegistryService _registry;
    private readonly ResourceObjectRegistryService _objectRegistry;
    private readonly IAudioProcessor _audioProcessor;
    private readonly ObjectKeyBuilder _keyBuilder;
    private readonly IObjectStorageAdapter _storage;
    private readonly AudioProcessingOptions _audioOptions;
    private readonly WorkspaceOptions _workspaceOptions;
    private readonly AudioTranscriptionRequestService _transcriptionRequests;
    private readonly ILogger<AudioUploadPipelineService> _logger;

    public AudioUploadPipelineService(
        UploadIngestService ingestService,
        LocalWorkspaceManager workspace,
        ResourceRegistryService registry,
        ResourceObjectRegistryService objectRegistry,
        IAudioProcessor audioProcessor,
        ObjectKeyBuilder keyBuilder,
        IObjectStorageAdapter storage,
        IOptions<AudioProcessingOptions> audioOptions,
        IOptions<WorkspaceOptions> workspaceOptions,
        AudioTranscriptionRequestService transcriptionRequests,
        ILogger<AudioUploadPipelineService> logger)
    {
        _ingestService = ingestService;
        _workspace = workspace;
        _registry = registry;
        _objectRegistry = objectRegistry;
        _audioProcessor = audioProcessor;
        _keyBuilder = keyBuilder;
        _storage = storage;
        _audioOptions = audioOptions.Value;
        _workspaceOptions = workspaceOptions.Value;
        _transcriptionRequests = transcriptionRequests;
        _logger = logger;
    }

    // Reuse the shared upload security pipeline:
    // local staging, source hashing, size/signature checks
    // and malware scanning before media processing.
    public async Task<AudioUploadResult> UploadAsync(
        AudioUploadRequest request,
        CancellationToken ct = default)
    {
        // 1. Ingest and security validation
        var validationError = ValidatePersistedInputs(request);
        if (validationError is not null)
        {
            return new AudioUploadResult(
                AudioUploadOutcome.RejectedIngest,
                ResourceId: null,
                AttachmentId: null,
                SourceSha256: null,
                SourceSizeBytes: 0,
                Detail: validationError);
        }

        var videoExtraction = request.InputMode == AudioInputMode.VideoExtraction;
        var maxInputBytes = videoExtraction
            ? _audioOptions.MaxVideoExtractionInputSizeBytes
            : _audioOptions.MaxInputSizeBytes;
        var ingest = await _ingestService.IngestAsync(
            request.Content,
            ct,
            ResourceObjectType.Audios,
            maxInputBytes,
            videoExtraction);
        if (ingest.Status != UploadIngestStatus.Accepted)
        {
            return new AudioUploadResult(
                AudioUploadOutcome.RejectedIngest,
                ResourceId: null,
                AttachmentId: null,
                SourceSha256: ingest.SourceSha256,
                SourceSizeBytes: ingest.SizeBytes,
                Detail: ingest.Detail ?? ingest.Status.ToString());
        }

        string? jobId = null;

        try
        {
            if (videoExtraction
                    ? ingest.DetectedType?.ResourceType != ResourceObjectType.Videos
                    : ingest.DetectedType?.ResourceType != ResourceObjectType.Audios)
            {
                return new AudioUploadResult(
                    AudioUploadOutcome.RejectedNotAudio,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: videoExtraction
                        ? "Extraction input must be a supported video container."
                        : $"Detected type '{ingest.DetectedType?.ResourceType}' is not audio.");
            }

            var workspaceInputLimit = videoExtraction
                ? _workspaceOptions.MaxVideoSizeBytes
                : _workspaceOptions.MaxAudioSizeBytes;
            if (ingest.SizeBytes > workspaceInputLimit)
            {
                return new AudioUploadResult(
                    AudioUploadOutcome.RejectedIngest,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: $"Upload ({ingest.SizeBytes} bytes) exceeded the workspace input limit ({workspaceInputLimit} bytes).");
            }

            if (ingest.SizeBytes > maxInputBytes)
            {
                return new AudioUploadResult(
                    AudioUploadOutcome.RejectedIngest,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: $"Upload ({ingest.SizeBytes} bytes) exceeded the mode input limit ({maxInputBytes} bytes).");
            }

            if (ingest.SizeBytes != new FileInfo(ingest.SourcePath!).Length)
            {
                return new AudioUploadResult(
                    AudioUploadOutcome.RejectedIngest,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: "Ingested source changed after hashing; upload was rejected.");
            }

            // 2. Validate processing profile
            var profileId = string.IsNullOrWhiteSpace(request.ProfileIdOverride)
                ? _audioOptions.ProfileId
                : request.ProfileIdOverride.Trim();
            var profileVersion = string.IsNullOrWhiteSpace(request.ProfileVersionOverride)
                ? _audioOptions.ProfileVersion
                : request.ProfileVersionOverride.Trim();

            if (!string.Equals(profileId, AudioProcessingOptions.DefaultProfileId, StringComparison.Ordinal) ||
                !string.Equals(profileVersion, AudioProcessingOptions.DefaultProfileVersion, StringComparison.Ordinal))
            {
                return new AudioUploadResult(
                    AudioUploadOutcome.RejectedInvalidAudio,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: $"Unsupported audio processing profile '{profileId}' v'{profileVersion}'.");
            }

            if (!string.Equals(_audioOptions.ProfileId, AudioProcessingOptions.DefaultProfileId, StringComparison.Ordinal) ||
                !string.Equals(_audioOptions.ProfileVersion, AudioProcessingOptions.DefaultProfileVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Configured audio profile '{_audioOptions.ProfileId}' v'{_audioOptions.ProfileVersion}' does not match the supported canonical profile.");
            }

            // 3. Prepare audio inspection before reservation
            // Inspection shares the processor's concurrency gate and starts the one media deadline
            // that is carried through output verification and waveform generation.
            AudioPreparedInspection prepared;
            try
            {
                prepared = request.InputMode == AudioInputMode.Audio
                    ? await _audioProcessor.InspectAsync(
                        ingest.SourcePath!,
                        ingest.SourceSha256!,
                        ingest.SizeBytes,
                        ct)
                    : await _audioProcessor.InspectAsync(
                        ingest.SourcePath!,
                        ingest.SourceSha256!,
                        ingest.SizeBytes,
                        request.InputMode,
                        ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Audio input inspection failed before reservation.");
                return new AudioUploadResult(
                    AudioUploadOutcome.RejectedInvalidAudio,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Detail: "Audio inspection failed or exceeded its processing deadline.");
            }

            // Complete security and media inspection before reservation.
            // Carry the prepared inspection and its deadline into processing
            // to avoid repeating input inspection for a newly reserved resource.
            var inspection = prepared.Inspection;
            if (!inspection.IsValid)
            {
                return new AudioUploadResult(
                    AudioUploadOutcome.RejectedInvalidAudio,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Inspection: inspection,
                    Detail: inspection.Detail ?? $"Audio inspection failed ({inspection.FailureReason}).");
            }

            if (inspection.FileSizeBytes != ingest.SizeBytes)
            {
                return new AudioUploadResult(
                    AudioUploadOutcome.RejectedInvalidAudio,
                    ResourceId: null,
                    AttachmentId: null,
                    SourceSha256: ingest.SourceSha256,
                    SourceSizeBytes: ingest.SizeBytes,
                    Inspection: inspection,
                    Detail: "FFprobe inspection size does not match the hashed ingest payload.");
            }

            // 4. Reserve or reuse resource by source identity
            var reserve = await _registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                OwnerModule: request.OwnerModule,
                OwnerScope: request.OwnerScope,
                ResourceType: ResourceObjectType.Audios,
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
                    // Reuse đã commit attachment Active trên Resource Ready; đăng ký STT
                    // theo identity (transcript/job hiện có sẽ được tái sử dụng).
                    if (reserve.AttachmentId.HasValue)
                    {
                        await TryRegisterAutomaticTranscriptionAsync(reserve.ResourceId, reserve.AttachmentId.Value);
                    }

                    return new AudioUploadResult(
                        AudioUploadOutcome.ReusedReady,
                        reserve.ResourceId,
                        reserve.AttachmentId,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        Inspection: inspection,
                        Detail: "Reused existing Ready audio resource.");

                case ReservationOutcome.RestoredFromPendingDeletion:
                    // Restore đã commit Resource Ready + attachment Active; đăng ký STT tương tự reuse.
                    if (reserve.AttachmentId.HasValue)
                    {
                        await TryRegisterAutomaticTranscriptionAsync(reserve.ResourceId, reserve.AttachmentId.Value);
                    }

                    return new AudioUploadResult(
                        AudioUploadOutcome.RestoredFromPendingDeletion,
                        reserve.ResourceId,
                        reserve.AttachmentId,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        Inspection: inspection,
                        Detail: "Restored existing PendingDeletion audio resource to Ready.");

                case ReservationOutcome.AlreadyPending:
                    return new AudioUploadResult(
                        AudioUploadOutcome.AlreadyPending,
                        reserve.ResourceId,
                        AttachmentId: null,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        Inspection: inspection,
                        Detail: "Audio resource is currently Pending processing by another request.");
            }

            // 5. Process newly reserved audio
            jobId = reserve.ResourceId.ToString("N");
            try
            {
                var outputDir = _workspace.GetProcessingOutputDirectory(jobId);
                var processed = request.InputMode == AudioInputMode.Audio
                    ? await _audioProcessor.ProcessAsync(ingest.SourcePath!, outputDir, prepared, ct)
                    : await _audioProcessor.ProcessAsync(ingest.SourcePath!, outputDir, prepared, request.InputMode, ct);
                if (!processed.IsSuccess || string.IsNullOrWhiteSpace(processed.OutputPath))
                {
                    await _registry.MarkFailedIfStillPendingAsync(reserve.ResourceId, CancellationToken.None);
                    return new AudioUploadResult(
                        AudioUploadOutcome.RejectedInvalidAudio,
                        reserve.ResourceId,
                        AttachmentId: null,
                        ingest.SourceSha256,
                        ingest.SizeBytes,
                        Inspection: processed.Inspection ?? inspection,
                        Detail: "Audio processing failed.");
                }

                // 6. Validate canonical output and audio metadata
                var outputInfo = new FileInfo(processed.OutputPath);
                if (!outputInfo.Exists || outputInfo.Length <= 0)
                {
                    throw new InvalidOperationException("Canonical audio output is missing or empty.");
                }

                if (outputInfo.Length != processed.OutputBytes)
                {
                    throw new InvalidOperationException(
                        $"Canonical audio output size mismatch (processed {processed.OutputBytes} bytes, actual {outputInfo.Length} bytes).");
                }

                if (string.IsNullOrWhiteSpace(processed.OutputCodec) ||
                    !double.IsFinite(processed.OutputDurationSeconds) ||
                    processed.OutputDurationSeconds <= 0 ||
                    processed.OutputDurationSeconds > _audioOptions.MaxDurationSeconds)
                {
                    throw new InvalidOperationException("Canonical audio output is missing valid codec/duration metadata or exceeds the configured duration limit.");
                }

                IReadOnlyList<float>? peaks = processed.Waveform is { Peaks.Count: > 0 } waveform
                    ? waveform.Peaks
                    : null;
                if (peaks is not null && peaks.Count > AudioObjectMetadata.MaxWaveformPeaks)
                {
                    peaks = peaks.Take(AudioObjectMetadata.MaxWaveformPeaks).ToArray();
                }
                //Persist technical metadata and optional waveform peaks in ResourceObject.AudioMetadataJson.
                // The waveform is visualization data, not a separate audio artifact in object storage.
                var metadata = new AudioObjectMetadata(
                    processed.OutputCodec,
                    processed.OutputChannels,
                    processed.OutputSampleRate,
                    peaks);
                if (!AudioObjectMetadata.TryValidate(metadata, out var metadataError))
                {
                    throw new InvalidOperationException($"Canonical audio metadata is invalid: {metadataError}");
                }

                var outputHash = await ComputeFileSha256Async(processed.OutputPath, ct);
                var objectKey = _keyBuilder.BuildKey(
                    request.OwnerModule,
                    request.OwnerScope,
                    ResourceObjectType.Audios,
                    jobId,
                    FfmpegAudioProcessor.OutputFileName);

                // 7. Publish object through inventory-controlled storage
                var expectedObject = new ExpectedResourceObject(
                    ObjectKey: objectKey,
                    Role: CanonicalRole,
                    ContentType: CanonicalContentType,
                    IsRequired: true,
                    ImageRoles: null,
                    Width: null,
                    Height: null);

                // Persist expected inventory before any S3 PUT for partial-write recovery.
                await _objectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, [expectedObject], ct);

                await using (var fs = File.OpenRead(processed.OutputPath))
                {
                    await _storage.PutObjectAsync(objectKey, fs, CanonicalContentType, ct);
                }

                await _objectRegistry.MarkObjectStoredAsync(
                    reserve.ResourceId,
                    objectKey,
                    outputInfo.Length,
                    outputHash,
                    ct);

                var head = await _storage.HeadObjectAsync(objectKey, ct);
                if (head is null || head.ContentLength != outputInfo.Length)
                {
                    throw new InvalidOperationException(
                        $"S3 HEAD verification failed for '{objectKey}' (expected {outputInfo.Length}, got {head?.ContentLength.ToString() ?? "null"}).");
                }

                // 8. Mark resource Ready and create Active attachment
                // Persist validated audio metadata before Resource becomes Ready.
                await _objectRegistry.MarkAudioObjectVerifiedAsync(
                    reserve.ResourceId,
                    objectKey,
                    processed.OutputDurationSeconds,
                    metadata,
                    ct);

                var attachmentId = await _registry.MarkReadyAsync(
                    reserve.ResourceId,
                    request.ContextId,
                    request.ContextUnit,
                    request.FileName,
                    expectedRequiredCount: 1,
                    ct);

                // MarkReadyAsync đã commit Resource Ready + Attachment Active (transaction riêng).
                // Chỉ sau commit mới đăng ký STT; không chờ inference và không đổi kết quả upload.
                await TryRegisterAutomaticTranscriptionAsync(reserve.ResourceId, attachmentId);

                var canonicalObject = new PublishedAudioObject(
                    CanonicalRole,
                    objectKey,
                    outputInfo.Length,
                    CanonicalContentType,
                    outputHash,
                    processed.OutputDurationSeconds,
                    metadata);

                return new AudioUploadResult(
                    AudioUploadOutcome.PublishedNew,
                    reserve.ResourceId,
                    attachmentId,
                    ingest.SourceSha256,
                    ingest.SizeBytes,
                    canonicalObject,
                    processed.Inspection ?? inspection,
                    "Published canonical audio.webm.");
            }
            // 9. Handle failures and clean up local workspaces
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await _registry.MarkFailedIfStillPendingAsync(reserve.ResourceId, CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Audio upload processing/storage failed for Resource {ResourceId}.", reserve.ResourceId);
                await _registry.MarkFailedIfStillPendingAsync(reserve.ResourceId, CancellationToken.None);
                return new AudioUploadResult(
                    AudioUploadOutcome.FailedStorageOrPublish,
                    reserve.ResourceId,
                    AttachmentId: null,
                    ingest.SourceSha256,
                    ingest.SizeBytes,
                    Inspection: inspection,
                    Detail: "Audio publication failed.");
            }
        }
        finally
        {
            CleanupWorkspaceBestEffort(ingest.UploadId, jobId);
        }
    }

    // PSEUDOCODE (nghiệp vụ đã chốt):
    //   Sau khi audio Resource đã Ready, canonical object đã Verified
    //   và Attachment đã Active (đã commit thành công):
    //     Yêu cầu đăng ký transcription job.
    //     Nếu transcript hoặc job phù hợp đã tồn tại -> tái sử dụng, không tạo trùng.
    //     Không chờ Whisper xử lý xong; trả kết quả upload cho caller như hiện tại.
    //     Nếu không đăng ký được STT job -> ghi log lỗi để có thể yêu cầu lại thủ công,
    //     KHÔNG chuyển audio Resource thành Failed và không làm fail upload.
    // Giới hạn PoC: nếu process crash giữa lúc audio Ready và đăng ký job, cần manual
    // request để khôi phục; chưa có outbox/reconciliation service.
    private async Task TryRegisterAutomaticTranscriptionAsync(Guid resourceId, Guid attachmentId)
    {
        try
        {
            // Audio đã commit Ready; dùng CancellationToken.None để việc hủy request
            // không làm mất đăng ký STT của một audio đã thành công.
            var result = await _transcriptionRequests.RegisterAutomaticAsync(attachmentId, CancellationToken.None);
            if (result.Outcome is not (
                TranscriptionRegistrationOutcome.QueuedNew or
                TranscriptionRegistrationOutcome.JobActive or
                TranscriptionRegistrationOutcome.TranscriptAvailable))
            {
                _logger.LogWarning(
                    "Automatic transcription registration did not queue a job for Resource {ResourceId}, Attachment {AttachmentId}: outcome={Outcome}, detail={Detail}",
                    resourceId,
                    attachmentId,
                    result.Outcome,
                    result.Detail);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Automatic transcription registration failed for Resource {ResourceId}, Attachment {AttachmentId}. Audio remains Ready; request transcription manually to retry.",
                resourceId,
                attachmentId);
        }
    }

    private static string? ValidatePersistedInputs(AudioUploadRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.OwnerModule) || request.OwnerModule.Length > 64)
            return "OwnerModule is required and must not exceed 64 characters.";
        if (string.IsNullOrWhiteSpace(request.OwnerScope) || request.OwnerScope.Length > 64)
            return "OwnerScope is required and must not exceed 64 characters.";
        if (string.IsNullOrWhiteSpace(request.ContextId) || request.ContextId.Length > 128)
            return "ContextId is required and must not exceed 128 characters.";
        if (string.IsNullOrWhiteSpace(request.ContextUnit) || request.ContextUnit.Length > 64)
            return "ContextUnit is required and must not exceed 64 characters.";
        if (string.IsNullOrWhiteSpace(request.FileName) || request.FileName.Length > 260)
            return "FileName is required and must not exceed 260 characters.";
        if (request.ProfileIdOverride?.Length > 64 || request.ProfileVersionOverride?.Length > 32)
            return "Audio profile identity is invalid.";
        return null;
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexStringLower(hash);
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
