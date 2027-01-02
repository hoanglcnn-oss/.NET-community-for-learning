using CrmCommunity.Web.Options;

namespace CrmCommunity.Web.Services.Processing.Document;

// Phân loại cấu trúc PDF để quyết định cho phép tối ưu hay bắt buộc giữ nguyên bản gốc/từ chối.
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

// Thông tin hình học của 1 trang PDF (MediaBox, CropBox, góc xoay Rotation).
public sealed record PdfPageGeometry(
    int PageNumber,
    double[] MediaBox,
    double[] CropBox,
    int Rotation);

// Kết quả kiểm tra cấu trúc & bảo mật PDF (mã hóa, form, chữ ký, action nguy hiểm, file nhúng, exit code qpdf).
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

// Kết quả xử lý PDF theo DocumentProcessingPolicy (có giữ nguyên bản gốc hay đã chạy subprocess tối ưu, file output & hash).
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

// Hợp đồng bộ xử lý tài liệu PDF: tách riêng bước kiểm tra cấu trúc (chỉ-đọc) và bước xử lý theo policy.
public interface IDocumentProcessor
{
    // Kiểm tra cấu trúc & an toàn PDF (chỉ-đọc, không tạo file output).
    Task<PdfStructuralInspection> InspectAsync(
        string sourceFilePath,
        CancellationToken cancellationToken = default);

    // Xử lý PDF theo DocumentProcessingPolicy (giữ nguyên bản gốc hoặc tối ưu tùy kết quả phân loại).
    Task<DocumentProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        DocumentProcessingPolicy policy,
        CancellationToken cancellationToken = default);
}
