using CrmCommunity.Web.Options;

namespace CrmCommunity.Web.Services.Processing;

public enum PdfClassification
{
    Ordinary = 0,
    UnsignedInteractiveForm = 1,
    EmptySignatureField = 2,
    Signed = 3,
    Encrypted = 4,
    UnsafeActionOrEmbeddedFile = 5,
    InvalidOrCorrupt = 6
}

public sealed record PdfPageGeometry(
    int PageNumber,
    double[] MediaBox,
    double[] CropBox,
    int Rotation);

public sealed record PdfStructuralInspection(
    bool IsValid,
    PdfClassification Classification,
    int PageCount,
    bool IsEncrypted,
    bool HasAcroForm,
    bool HasEmptySignatureField,
    bool HasPopulatedSignature,
    bool HasUnsafeActions,
    bool HasEmbeddedFiles,
    int QpdfExitCode,
    string? Detail,
    IReadOnlyList<PdfPageGeometry>? PageGeometries = null);

public sealed record DocumentProcessingResult(
    bool IsSuccess,
    string? FailureReason,
    DocumentProcessingPolicy PolicyRequested,
    PdfClassification Classification,
    bool IsPreserved,
    bool OptimizationSubprocessExecuted,
    int PageCount,
    long SourceSizeBytes,
    long OutputSizeBytes,
    string? OutputFilePath,
    string? OutputHashSha256,
    string ContentType,
    string? DecisionReason,
    PdfStructuralInspection? Inspection)
{
    public static DocumentProcessingResult Failure(
        DocumentProcessingPolicy policy,
        PdfClassification classification,
        string reason,
        long sourceSizeBytes = 0,
        PdfStructuralInspection? inspection = null) =>
        new(
            IsSuccess: false,
            FailureReason: reason,
            PolicyRequested: policy,
            Classification: classification,
            IsPreserved: false,
            OptimizationSubprocessExecuted: false,
            PageCount: inspection?.PageCount ?? 0,
            SourceSizeBytes: sourceSizeBytes,
            OutputSizeBytes: 0,
            OutputFilePath: null,
            OutputHashSha256: null,
            ContentType: "application/pdf",
            DecisionReason: reason,
            Inspection: inspection);
}

public interface IDocumentProcessor
{
    Task<PdfStructuralInspection> InspectAsync(
        string sourceFilePath,
        CancellationToken cancellationToken = default);

    Task<DocumentProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        DocumentProcessingPolicy policy,
        CancellationToken cancellationToken = default);
}
