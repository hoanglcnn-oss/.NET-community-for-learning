namespace ResourceLab.ImageBenchmark;

public sealed record EnvironmentInfo(
    DateTimeOffset CapturedAtUtc,
    string OsDescription,
    string ProcessArchitecture,
    string DotNetVersion,
    string CpuName,
    int LogicalProcessorCount,
    double TotalPhysicalMemoryGb,
    string SkiaSharpVersion,
    string ProfileId,
    string ProfileVersion,
    int SamplingIntervalMs,
    int MeasuredRunsPerImage);

public sealed record DatasetEntry(
    string Id,
    string RoleDescription,
    string FileName,
    string FilePath,
    long SourceBytes,
    string Sha256,
    string MagicHex,
    string? SignatureDetectedMediaType,
    string? SignatureDetectedResourceType,
    string? SkiaEncodedFormat,
    int RawWidth,
    int RawHeight,
    string? EncodedOrigin,
    int OrientedWidth,
    int OrientedHeight,
    bool HasAlpha,
    bool IsDerived,
    string? Notes);

public sealed record VariantStorageMetric(
    string Role,
    string ObjectPath,
    string OutputFormat,
    int Quality,
    int Width,
    int Height,
    long SizeBytes,
    string OutputSha256);

public sealed record ImageStorageResult(
    string Id,
    string FileName,
    string ActualSourceFormat,
    int OrientedWidth,
    int OrientedHeight,
    bool HasAlpha,
    string? EncodedOrigin,
    string SourceSha256,
    long SourceBytes,
    IReadOnlyList<VariantStorageMetric> Variants,
    long TotalStoredBytes,
    long StorageDeltaBytes,
    double StorageSavingPercent);

public sealed record ProcessingRunMeasurement(
    string Id,
    int RunIndex,
    double ProcessingElapsedMs,
    double ProcessCpuDeltaMs,
    long BaselineWorkingSetBytes,
    long ObservedPeakWorkingSetBytes,
    long PeakWorkingSetDeltaBytes,
    int WorkingSetSampleCount,
    long PeakOutputDiskBytes,
    long PeakWorkspaceDiskBytes,
    long GcAllocatedBytes);

public sealed record ProcessingSummary(
    string Id,
    string FileName,
    long SourceBytes,
    int OrientedWidth,
    int OrientedHeight,
    int MeasuredRunCount,
    double MedianProcessingElapsedMs,
    double MinProcessingElapsedMs,
    double MaxProcessingElapsedMs,
    double MedianProcessCpuDeltaMs,
    long MaxObservedPeakWorkingSetBytes,
    long MedianPeakWorkingSetDeltaBytes,
    long PeakOutputDiskBytes,
    long PeakWorkspaceDiskBytes,
    long MedianGcAllocatedBytes);

public sealed record CorruptGateResult(
    string Id,
    string FileName,
    long SourceBytes,
    string? SignatureDetectedMediaType,
    bool ProcessorSucceeded,
    string? ProcessorFailureReason,
    int OutputFileCount);

public sealed record PhaseAReport(
    EnvironmentInfo Environment,
    IReadOnlyList<DatasetEntry> Dataset,
    IReadOnlyList<ImageStorageResult> StorageResults,
    IReadOnlyList<ProcessingRunMeasurement> ProcessingRuns,
    IReadOnlyList<ProcessingSummary> ProcessingSummaries,
    CorruptGateResult CorruptGate);

public sealed record E2EImageRunResult(
    string Id,
    string FileName,
    string Outcome,
    Guid? ResourceId,
    Guid? AttachmentId,
    long SourceBytes,
    long TotalVariantBytes,
    double EndToEndElapsedMs,
    int ProcessorInvocationsDelta,
    int S3PutDelta,
    int S3HeadDelta,
    IReadOnlyList<string> UploadedObjectKeys,
    string? Detail);

public sealed record DedupComparisonResult(
    string OriginalId,
    string DuplicateId,
    string Scope,
    string ContextUnit,
    string Outcome,
    Guid? OriginalResourceId,
    Guid? DuplicateResourceId,
    Guid? OriginalAttachmentId,
    Guid? DuplicateAttachmentId,
    int SqlResourceCountForIdentity,
    int SqlAttachmentCountForIdentity,
    int SqlObjectCountForIdentity,
    long AdditionalStoredBytes,
    int AdditionalProcessorInvocations,
    int AdditionalS3PutOperations,
    long DedupSavedBytes,
    double EndToEndElapsedMs);

public sealed record E2ECorruptGateResult(
    string Id,
    string Outcome,
    Guid? ResourceId,
    Guid? AttachmentId,
    string? SqlResourceStatus,
    int SqlAttachmentCount,
    int AdditionalS3PutOperations,
    bool WorkspaceUploadsClean,
    bool WorkspaceProcessingClean,
    string? Detail);

public sealed record CleanupVerificationResult(
    string Scope,
    DateTimeOffset ExecutedAtUtc,
    int TrackedKeysCount,
    int DeletedKeysCount,
    int HeadNotFoundVerifiedCount,
    int RemainingSqlResources,
    int RemainingSqlAttachments,
    int RemainingSqlObjects,
    int RemainingSqlJobs,
    bool AllVerified);

public sealed record PhaseBReport(
    DateTimeOffset ExecutedAtUtc,
    string Scope,
    string ContextUnit,
    string StorageEndpoint,
    string BucketName,
    string BasePrefix,
    string ClamAvHost,
    int ClamAvPort,
    IReadOnlyList<E2EImageRunResult> E2ERuns,
    DedupComparisonResult DedupResult,
    E2ECorruptGateResult CorruptGate,
    CleanupVerificationResult? Cleanup);
