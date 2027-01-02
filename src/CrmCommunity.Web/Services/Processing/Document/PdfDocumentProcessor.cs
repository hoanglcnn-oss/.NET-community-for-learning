using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.Document;

// Bộ xử lý tài liệu PDF: ưu tiên tính toàn vẹn trước dung lượng — dùng qpdf để kiểm tra
// cấu trúc/bảo mật, chỉ tối ưu khi an toàn và kiểm chứng đạt, luôn xuất đúng 1 file final.pdf.
//
// PSEUDOCODE TỔNG QUAN (có SemaphoreSlim giới hạn đồng thời, timeout & trần MaxTempWorkspaceBytes):
//   1. InspectAsync / InspectCoreAsync: qpdf --check (chỉ exit 0 là valid) + qpdf --json phân loại
//      -> Reject nếu hỏng, mã hóa hoặc chứa unsafe action / embedded file.
//   2. Mandatory Preserve (Signed / UnsignedInteractiveForm / EmptySignatureField)
//      hoặc policy == Preserve -> copy nguyên source sang final.pdf (không chạy subprocess nén).
//   3. Optimize -> tạo candidate.pdf:
//        Lossless : qpdf (--object-streams=generate --recompress-flate --compression-level=9)
//        Balanced : Ghostscript (-dSAFER -dPDFSETTINGS=/ebook)
//   4. Verify Candidate & Fallback:
//        Đạt hết (exit 0, trong workspace budget, candidateSize < sourceLength,
//        re-inspect hợp lệ, khớp số trang & page geometry) -> dùng candidate làm final.pdf.
//        Ngược lại -> xóa candidate, fallback copy source hợp lệ sang final.pdf.
public sealed class PdfDocumentProcessor(IOptions<DocumentProcessingOptions> options) : IDocumentProcessor, IDisposable
{
    private const string PdfContentType = "application/pdf";
    private const double GeometryTolerancePoints = 0.5;

    private static readonly HashSet<string> UnsafeActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/JavaScript", "/JS", "/Launch", "/SubmitForm", "/ImportData",
        "/ResetForm", "/GoToR", "/GoToE", "/RichMedia", "/Rendition",
        "/Sound", "/Movie", "/Thread"
    };

    private readonly DocumentProcessingOptions _options = options.Value;
    private readonly SemaphoreSlim _concurrencyGate = new(
        Math.Max(1, options.Value.MaxConcurrentJobs),
        Math.Max(1, options.Value.MaxConcurrentJobs));

    // Kiểm tra kích thước hợp lệ rồi chạy qpdf inspect dưới concurrency gate (chỉ-đọc, không ghi output).
    public async Task<PdfStructuralInspection> InspectAsync(
        string sourceFilePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return InvalidInspection(-1, "Source PDF file does not exist.");
        }

        var sourceLength = new FileInfo(sourceFilePath).Length;
        if (sourceLength <= 0 || sourceLength > _options.MaxDocumentSizeBytes)
        {
            return InvalidInspection(
                -1,
                $"PDF size ({sourceLength} B) is outside allowed bounds (1..{_options.MaxDocumentSizeBytes} B).");
        }

        await _concurrencyGate.WaitAsync(cancellationToken);
        try
        {
            return await InspectCoreAsync(sourceFilePath, cancellationToken);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    // Sử dụng qpdf thay vì tự triển khai PDF parser.
    // C# phân tích kết quả và áp dụng chính sách kiểm tra của ResourceLab.
    private async Task<PdfStructuralInspection> InspectCoreAsync(
        string sourceFilePath,
        CancellationToken cancellationToken)
    {
        // --check: kiểm tra cấu trúc PDF.
        var check = await RunProcessAsync(
            _options.QpdfExecutablePath,
            ["--check", sourceFilePath],
            TimeSpan.FromSeconds(_options.QpdfTimeoutSeconds),
            maxStdOutBytes: _options.MaxSubprocessLogBytes,
            maxStdErrBytes: _options.MaxSubprocessLogBytes,
            workspaceMonitorDir: null,
            sourceBytesForWorkspace: 0,
            cancellationToken);

        if (check.TimedOut)
        {
            return InvalidInspection(-1, $"qpdf --check timed out after {_options.QpdfTimeoutSeconds}s.");
        }

        if (check.OutputLimitExceeded)
        {
            return InvalidInspection(-1, "qpdf --check output exceeded configured log byte limit.");
        }

        // Exit code 0 = clean valid PDF; exit code 3 = warnings/recovery (do NOT treat recovered as valid).
        if (check.ExitCode != 0)
        {
            var combined = $"{check.StdOut}\n{check.StdErr}";
            if (combined.Contains("invalid password", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("password is required", StringComparison.OrdinalIgnoreCase) ||
                (combined.Contains("File is encrypted", StringComparison.OrdinalIgnoreCase) && check.ExitCode == 2))
            {
                return new PdfStructuralInspection(
                    IsValid: false,
                    Classification: PdfClassification.Encrypted,
                    PageCount: 0,
                    IsEncrypted: true,
                    HasAcroForm: false,
                    HasEmptySignatureField: false,
                    HasPopulatedSignature: false,
                    HasUnsafeActions: false,
                    HasEmbeddedFiles: false,
                    QpdfExitCode: check.ExitCode,
                    Detail: "Encrypted PDF is rejected by PoC policy because full structural/content inspection cannot be guaranteed.",
                    PageGeometries: []);
            }

            var reason = check.ExitCode == 3
                ? $"PDF required recovery or produced structural warnings (qpdf exit code 3): {TrimDetail(check.StdErr, check.StdOut)}"
                : $"PDF failed structural validation (qpdf exit code {check.ExitCode}): {TrimDetail(check.StdErr, check.StdOut)}";
            return InvalidInspection(check.ExitCode, reason);
        }

        // --json: xuất thông tin cấu trúc PDF.
        // --json-stream-data=none: không xuất payload của stream,
        // nhằm hạn chế dung lượng JSON cần xử lý.
        var jsonRun = await RunProcessAsync(
            _options.QpdfExecutablePath,
            ["--json", "--json-stream-data=none", sourceFilePath],
            TimeSpan.FromSeconds(_options.QpdfTimeoutSeconds),
            maxStdOutBytes: _options.MaxQpdfJsonOutputBytes,
            maxStdErrBytes: _options.MaxSubprocessLogBytes,
            workspaceMonitorDir: null,
            sourceBytesForWorkspace: 0,
            cancellationToken);

        if (jsonRun.TimedOut)
        {
            return InvalidInspection(-1, $"qpdf --json timed out after {_options.QpdfTimeoutSeconds}s.");
        }

        if (jsonRun.OutputLimitExceeded)
        {
            return InvalidInspection(-1, $"qpdf --json output exceeded MaxQpdfJsonOutputBytes ({_options.MaxQpdfJsonOutputBytes} B).");
        }

        if (jsonRun.ExitCode != 0)
        {
            return InvalidInspection(
                jsonRun.ExitCode,
                $"qpdf --json failed (exit {jsonRun.ExitCode}): {TrimDetail(jsonRun.StdErr, jsonRun.StdOut)}");
        }

        return ParseQpdfJson(jsonRun.StdOut, check.ExitCode);
    }

    // Điều phối toàn bộ pipeline PDF: inspect -> reject / mandatory preserve / optimize -> verify & fallback -> final.pdf.
    public async Task<DocumentProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        DocumentProcessingPolicy policy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return DocumentProcessingResult.Failure(policy, PdfClassification.InvalidOrCorrupt, "Source PDF file does not exist.");
        }

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            return DocumentProcessingResult.Failure(policy, PdfClassification.InvalidOrCorrupt, "Output directory must not be empty.");
        }

        var sourceLength = new FileInfo(sourceFilePath).Length;
        if (sourceLength <= 0 || sourceLength > _options.MaxDocumentSizeBytes)
        {
            return DocumentProcessingResult.Failure(
                policy,
                PdfClassification.InvalidOrCorrupt,
                $"PDF size ({sourceLength} B) is outside allowed bounds (1..{_options.MaxDocumentSizeBytes} B).",
                sourceLength);
        }

        await _concurrencyGate.WaitAsync(cancellationToken);
        var createdFiles = new List<string>();
        try
        {
            var inspection = await InspectCoreAsync(sourceFilePath, cancellationToken);
            if (!inspection.IsValid)
            {
                return DocumentProcessingResult.Failure(
                    policy,
                    inspection.Classification,
                    inspection.Detail ?? "PDF failed structural or policy inspection.",
                    sourceLength,
                    inspection);
            }

            if (inspection.PageCount <= 0 || inspection.PageCount > _options.MaxPages)
            {
                return DocumentProcessingResult.Failure(
                    policy,
                    PdfClassification.InvalidOrCorrupt,
                    $"PDF page count ({inspection.PageCount}) exceeds allowed range (1..{_options.MaxPages}).",
                    sourceLength,
                    inspection);
            }

            // Enforce workspace budget on BOTH Preserve and Transform paths (source + canonical output)
            if (sourceLength * 2 > _options.MaxTempWorkspaceBytes)
            {
                return DocumentProcessingResult.Failure(
                    policy,
                    PdfClassification.InvalidOrCorrupt,
                    $"Required workspace footprint ({sourceLength * 2} B) exceeds MaxTempWorkspaceBytes ({_options.MaxTempWorkspaceBytes} B).",
                    sourceLength,
                    inspection);
            }

            Directory.CreateDirectory(outputDirectory);
            var finalPath = Path.Combine(outputDirectory, "final.pdf");
            var sourceHash = await ComputeSha256Async(sourceFilePath, cancellationToken);

            // PDF có chữ ký, signature field trống hoặc interactive form bắt buộc
            // giữ nguyên source để bảo vệ chữ ký và chức năng biểu mẫu.
            var isMandatoryPreserve = inspection.Classification is
                PdfClassification.Signed or
                PdfClassification.UnsignedInteractiveForm or
                PdfClassification.EmptySignatureField;

            if (isMandatoryPreserve || policy == DocumentProcessingPolicy.Preserve)
            {
                File.Copy(sourceFilePath, finalPath, overwrite: true);
                createdFiles.Add(finalPath);

                var reason = isMandatoryPreserve
                    ? $"Mandatory Preserve ({inspection.Classification}): optimization subprocess skipped to protect document integrity."
                    : "Preserve policy requested; source bytes retained as canonical.";

                return new DocumentProcessingResult(
                    IsSuccess: true,
                    FailureReason: null,
                    PolicyRequested: policy,
                    Classification: inspection.Classification,
                    IsPreserved: true,
                    OptimizationSubprocessExecuted: false,
                    PageCount: inspection.PageCount,
                    SourceSizeBytes: sourceLength,
                    OutputSizeBytes: sourceLength,
                    OutputFilePath: finalPath,
                    OutputHashSha256: sourceHash,
                    ContentType: PdfContentType,
                    DecisionReason: reason,
                    Inspection: inspection
                    );
            }

            var candidatePath = Path.Combine(outputDirectory, "candidate.pdf");
            createdFiles.Add(candidatePath);

            ProcessRunResult optRun;
            if (policy == DocumentProcessingPolicy.Lossless)
            {
                // --object-streams=generate: gom các object phù hợp vào object stream.
                // --recompress-flate: nén lại các Flate stream.
                // --compression-level=9: sử dụng mức nén Flate cao nhất.
                optRun = await RunProcessAsync(
                    _options.QpdfExecutablePath,
                    ["--object-streams=generate", "--recompress-flate", "--compression-level=9", sourceFilePath, candidatePath],
                    TimeSpan.FromSeconds(_options.QpdfTimeoutSeconds),
                    maxStdOutBytes: _options.MaxSubprocessLogBytes,
                    maxStdErrBytes: _options.MaxSubprocessLogBytes,
                    workspaceMonitorDir: outputDirectory,
                    sourceBytesForWorkspace: sourceLength,
                    cancellationToken);
            }
            else
            {
                // Balanced (Experimental): Ghostscript với /ebook có thể giảm dung lượng
                // mạnh hơn Lossless nhưng cũng có thể làm thay đổi chất lượng hình ảnh
                // hoặc đặc điểm tài liệu. Giữ -dSAFER theo chính sách xử lý hiện tại.
                optRun = await RunProcessAsync(
                    _options.GhostscriptExecutablePath,
                    [
                        "-sDEVICE=pdfwrite",
                        "-dCompatibilityLevel=1.7",
                        "-dPDFSETTINGS=/ebook",
                        "-dNOPAUSE",
                        "-dQUIET",
                        "-dBATCH",
                        "-dSAFER",
                        $"-sOutputFile={candidatePath}",
                        sourceFilePath
                    ],
                    TimeSpan.FromSeconds(_options.GhostscriptTimeoutSeconds),
                    maxStdOutBytes: _options.MaxSubprocessLogBytes,
                    maxStdErrBytes: _options.MaxSubprocessLogBytes,
                    workspaceMonitorDir: outputDirectory,
                    sourceBytesForWorkspace: sourceLength,
                    cancellationToken);
            }

            var candidateValid = false;
            long candidateSize = 0;
            string fallbackReason = string.Empty;

            if (optRun.TimedOut)
            {
                fallbackReason = $"{policy} optimization timed out; falling back to preserved source.";
            }
            else if (optRun.WorkspaceLimitExceeded)
            {
                fallbackReason = $"Sampled workspace footprint exceeded MaxTempWorkspaceBytes ({_options.MaxTempWorkspaceBytes} B); killed subprocess and preserved source.";
            }
            else if (optRun.OutputLimitExceeded)
            {
                fallbackReason = $"{policy} subprocess log output exceeded limit; preserved source.";
            }
            else if (optRun.ExitCode != 0 || !File.Exists(candidatePath))
            {
                fallbackReason = $"{policy} optimization failed (exit {optRun.ExitCode}); falling back to preserved source.";
            }
            else
            {
                // Chỉ xem xét candidate nếu workspace footprint tại thời điểm kiểm tra
                // nằm trong ngân sách và dung lượng candidate thực sự nhỏ hơn source.
                candidateSize = new FileInfo(candidatePath).Length;
                if (sourceLength + candidateSize > _options.MaxTempWorkspaceBytes)
                {
                    fallbackReason = $"Temp workspace footprint ({sourceLength + candidateSize} B) exceeded limit ({_options.MaxTempWorkspaceBytes} B); falling back to preserved source.";
                }
                else if (candidateSize >= sourceLength)
                {
                    fallbackReason = $"Optimized candidate ({candidateSize} B) did not reduce size vs source ({sourceLength} B); preserved source.";
                }
                else
                {
                    // Candidate phải đạt structural validity và security policy,
                    // giữ nguyên số trang và có page geometry tương đương.
                    // Các kiểm tra này không bảo đảm nội dung hiển thị giống nhau tuyệt đối.
                    var candInspection = await InspectCoreAsync(candidatePath, cancellationToken);
                    if (!candInspection.IsValid || candInspection.PageCount != inspection.PageCount)
                    {
                        fallbackReason = $"Optimized candidate failed structural/page-count verification (valid={candInspection.IsValid}, pages={candInspection.PageCount}/{inspection.PageCount}); preserved source.";
                    }
                    else if (!ArePageGeometriesEquivalent(inspection.PageGeometries, candInspection.PageGeometries, out var geomMismatch))
                    {
                        fallbackReason = $"Optimized candidate failed page geometry check ({geomMismatch}); preserved source.";
                    }
                    else
                    {
                        candidateValid = true;
                    }
                }
            }

            // Chọn candidate đã vượt qua toàn bộ điều kiện lựa chọn.
            if (candidateValid)
            {
                File.Move(candidatePath, finalPath, overwrite: true);

                createdFiles.Add(finalPath);
                var candHash = await ComputeSha256Async(finalPath, cancellationToken);

                return new DocumentProcessingResult(
                    IsSuccess: true,
                    FailureReason: null,
                    PolicyRequested: policy,
                    Classification: inspection.Classification,
                    IsPreserved: false,
                    OptimizationSubprocessExecuted: true,
                    PageCount: inspection.PageCount,
                    SourceSizeBytes: sourceLength,
                    OutputSizeBytes: candidateSize,
                    OutputFilePath: finalPath,
                    OutputHashSha256: candHash,
                    ContentType: PdfContentType,
                    DecisionReason: $"{policy} optimization reduced size from {sourceLength} B to {candidateSize} B and passed qpdf structural/page-count/geometry verification.",
                    Inspection: inspection);
            }

            // Fallback về source đã được xác thực nếu candidate không đạt yêu cầu.
            TryDeleteFile(candidatePath);
            File.Copy(sourceFilePath, finalPath, overwrite: true);

            createdFiles.Add(finalPath);
            return new DocumentProcessingResult(
                IsSuccess: true,
                FailureReason: null,
                PolicyRequested: policy,
                Classification: inspection.Classification,
                IsPreserved: true,
                OptimizationSubprocessExecuted: true,
                PageCount: inspection.PageCount,
                SourceSizeBytes: sourceLength,
                OutputSizeBytes: sourceLength,
                OutputFilePath: finalPath,
                OutputHashSha256: sourceHash,
                ContentType: PdfContentType,
                DecisionReason: fallbackReason,
                Inspection: inspection);
        }
        catch
        {
            foreach (var f in createdFiles)
            {
                TryDeleteFile(f);
            }
            throw;
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private static PdfStructuralInspection ParseQpdfJson(string jsonText, int checkExitCode)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;

        var isEncrypted = root.TryGetProperty("encrypt", out var encEl) &&
                          encEl.TryGetProperty("encrypted", out var encFlag) &&
                          encFlag.GetBoolean();

        if (isEncrypted)
        {
            return new PdfStructuralInspection(
                IsValid: false,
                Classification: PdfClassification.Encrypted,
                PageCount: 0,
                IsEncrypted: true,
                HasAcroForm: false,
                HasEmptySignatureField: false,
                HasPopulatedSignature: false,
                HasUnsafeActions: false,
                HasEmbeddedFiles: false,
                QpdfExitCode: checkExitCode,
                Detail: "Encrypted PDF is rejected by PoC policy because full structural/content inspection cannot be guaranteed.",
                PageGeometries: []);
        }
        // Thu thập các đặc điểm tài liệu phục vụ kiểm tra giới hạn,
        // security policy và lựa chọn processing policy.
        var pageCount = root.TryGetProperty("pages", out var pagesEl) && pagesEl.ValueKind == JsonValueKind.Array
            ? pagesEl.GetArrayLength()
            : 0;
        var hasEmbeddedFiles = root.TryGetProperty("attachments", out var attEl) &&
                               attEl.ValueKind == JsonValueKind.Object &&
                               attEl.EnumerateObject().Any();
        var hasAcroForm = root.TryGetProperty("acroform", out var acroEl) &&
                          acroEl.TryGetProperty("hasacroform", out var hasAfEl) &&
                          hasAfEl.GetBoolean();

        var hasUnsafeActions = false;
        var hasPopulatedSig = false;
        var hasEmptySig = false;
        var unsafeDetail = (string?)null;
        var pageGeometries = new List<PdfPageGeometry>();

        // Kiểm tra cả object dictionary và stream dictionary để phát hiện
        // unsafe action, embedded file, interactive form và signature field.
        if (root.TryGetProperty("qpdf", out var qpdfArr) &&
            qpdfArr.ValueKind == JsonValueKind.Array &&
            qpdfArr.GetArrayLength() >= 2 &&
            qpdfArr[1].ValueKind == JsonValueKind.Object)
        {
            var objMap = qpdfArr[1];
            foreach (var prop in objMap.EnumerateObject())
            {
                if (prop.Value.TryGetProperty("value", out var val))
                {
                    ScanElementForUnsafeAndSig(
                        val,
                        objMap,
                        ref hasEmbeddedFiles,
                        ref hasUnsafeActions,
                        ref unsafeDetail,
                        ref hasAcroForm,
                        ref hasPopulatedSig,
                        ref hasEmptySig);
                }

                // Also inspect stream dictionaries ("stream": { "dict": { ... } })
                if (prop.Value.TryGetProperty("stream", out var streamEl) &&
                    streamEl.TryGetProperty("dict", out var streamDict))
                {
                    ScanElementForUnsafeAndSig(
                        streamDict,
                        objMap,
                        ref hasEmbeddedFiles,
                        ref hasUnsafeActions,
                        ref unsafeDetail,
                        ref hasAcroForm,
                        ref hasPopulatedSig,
                        ref hasEmptySig);
                }
            }

            if (pagesEl.ValueKind == JsonValueKind.Array)
            {
                var pageIndex = 1;
                foreach (var pageEntry in pagesEl.EnumerateArray())
                {
                    if (pageEntry.TryGetProperty("object", out var pageRefEl) &&
                        pageRefEl.ValueKind == JsonValueKind.String)
                    {
                        pageGeometries.Add(ExtractEffectivePageGeometry(pageIndex, pageRefEl.GetString()!, objMap));
                    }
                    pageIndex++;
                }
            }
        }

        if (hasEmbeddedFiles || hasUnsafeActions)
        {
            return new PdfStructuralInspection(
                IsValid: false,
                Classification: PdfClassification.UnsafeActionOrEmbeddedFile,
                PageCount: pageCount,
                IsEncrypted: false,
                HasAcroForm: hasAcroForm,
                HasEmptySignatureField: hasEmptySig,
                HasPopulatedSignature: hasPopulatedSig,
                HasUnsafeActions: hasUnsafeActions,
                HasEmbeddedFiles: hasEmbeddedFiles,
                QpdfExitCode: checkExitCode,
                Detail: unsafeDetail ?? "PDF contains embedded files or active/unsafe content rejected by PoC policy.",
                PageGeometries: pageGeometries);
        }
        // Phân loại sau khi vượt qua security inspection. Ưu tiên signature
        // trước interactive form vì các đặc điểm có thể đồng thời tồn tại.
        // Signed ở đây là phát hiện chữ ký đã chứa dữ liệu, không xác minh mật mã.
        var classification = hasPopulatedSig
            ? PdfClassification.Signed
            : hasEmptySig
                ? PdfClassification.EmptySignatureField
                : hasAcroForm
                    ? PdfClassification.UnsignedInteractiveForm
                    : PdfClassification.Ordinary;

        return new PdfStructuralInspection(
            IsValid: true,
            Classification: classification,
            PageCount: pageCount,
            IsEncrypted: false,
            HasAcroForm: hasAcroForm,
            HasEmptySignatureField: hasEmptySig,
            HasPopulatedSignature: hasPopulatedSig,
            HasUnsafeActions: false,
            HasEmbeddedFiles: false,
            QpdfExitCode: checkExitCode,
            Detail: null,
            PageGeometries: pageGeometries);
    }

    private static PdfPageGeometry ExtractEffectivePageGeometry(int pageNumber, string pageRef, JsonElement objMap)
    {
        double[]? mediaBox = null; // Ranh giới vật lý của trang.
        double[]? cropBox = null;  // Vùng trang hiển thị hoặc in.
        int? rotation = null;      // Góc xoay hiển thị của trang.

        // Các thuộc tính hình học có thể được kế thừa từ Page Tree.
        // Duyệt từ page hiện tại lên Parent để tìm giá trị hiệu lực;
        // giới hạn độ sâu nhằm tránh traversal không giới hạn.
        var currentRef = pageRef;
        for (var depth = 0; depth < 32 && !string.IsNullOrWhiteSpace(currentRef); depth++)
        {
            var key = currentRef.StartsWith("obj:", StringComparison.Ordinal) ? currentRef : $"obj:{currentRef}";
            if (!objMap.TryGetProperty(key, out var objNode) ||
                !objNode.TryGetProperty("value", out var dict) ||
                dict.ValueKind != JsonValueKind.Object)
            {
                break;
            }

            mediaBox ??= TryReadBox(dict, "/MediaBox");
            cropBox ??= TryReadBox(dict, "/CropBox");
            if (!rotation.HasValue && dict.TryGetProperty("/Rotate", out var rotEl) && rotEl.TryGetInt32(out var rotVal))
            {
                rotation = ((rotVal % 360) + 360) % 360;
            }

            if (mediaBox is not null && cropBox is not null && rotation.HasValue)
            {
                break;
            }

            currentRef = dict.TryGetProperty("/Parent", out var parentEl) && parentEl.ValueKind == JsonValueKind.String
                ? parentEl.GetString()
                : null;
        }

        var resolvedMedia = mediaBox ?? [0, 0, 0, 0];
        var resolvedCrop = cropBox ?? (double[])resolvedMedia.Clone();
        return new PdfPageGeometry(pageNumber, resolvedMedia, resolvedCrop, rotation ?? 0);
    }

    private static double[]? TryReadBox(JsonElement dict, string propertyName)
    {
        if (!dict.TryGetProperty(propertyName, out var boxEl) ||
            boxEl.ValueKind != JsonValueKind.Array ||
            boxEl.GetArrayLength() != 4)
        {
            return null;
        }

        var arr = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (!boxEl[i].TryGetDouble(out arr[i]))
            {
                return null;
            }
        }
        return arr;
    }

    // So sánh rotation, MediaBox và CropBox của từng trang.
    // Cho phép sai số tọa độ nhỏ, không so sánh nội dung hoặc render từng trang.
    private static bool ArePageGeometriesEquivalent(
        IReadOnlyList<PdfPageGeometry>? source,
        IReadOnlyList<PdfPageGeometry>? candidate,
        out string? mismatchReason)
    {
        if (source is null || candidate is null || source.Count != candidate.Count)
        {
            mismatchReason = $"Page geometry count mismatch ({candidate?.Count ?? 0} vs {source?.Count ?? 0}).";
            return false;
        }

        for (var i = 0; i < source.Count; i++)
        {
            var s = source[i];
            var c = candidate[i];
            if (s.Rotation != c.Rotation)
            {
                mismatchReason = $"Page {s.PageNumber} rotation changed ({s.Rotation} -> {c.Rotation}).";
                return false;
            }

            for (var k = 0; k < 4; k++)
            {
                if (Math.Abs(s.MediaBox[k] - c.MediaBox[k]) > GeometryTolerancePoints)
                {
                    mismatchReason = $"Page {s.PageNumber} MediaBox mismatch.";
                    return false;
                }
                if (Math.Abs(s.CropBox[k] - c.CropBox[k]) > GeometryTolerancePoints)
                {
                    mismatchReason = $"Page {s.PageNumber} CropBox mismatch.";
                    return false;
                }
            }
        }

        mismatchReason = null;
        return true;
    }

    private static void ScanElementForUnsafeAndSig(
        JsonElement element,
        JsonElement objMap,
        ref bool hasEmbeddedFiles,
        ref bool hasUnsafeActions,
        ref string? unsafeDetail,
        ref bool hasAcroForm,
        ref bool hasPopulatedSig,
        ref bool hasEmptySig)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                ScanElementForUnsafeAndSig(item, objMap, ref hasEmbeddedFiles, ref hasUnsafeActions, ref unsafeDetail, ref hasAcroForm, ref hasPopulatedSig, ref hasEmptySig);
            }
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (element.TryGetProperty("/EmbeddedFiles", out _) ||
            (element.TryGetProperty("/Type", out var tEl) && tEl.ValueKind == JsonValueKind.String &&
             (tEl.GetString() == "/EmbeddedFile" ||
              (tEl.GetString() == "/Filespec" && element.TryGetProperty("/EF", out _)))))
        {
            hasEmbeddedFiles = true;
            unsafeDetail ??= "PDF contains embedded file (/EmbeddedFiles or /EmbeddedFile).";
        }

        if (element.TryGetProperty("/JavaScript", out _))
        {
            hasUnsafeActions = true;
            unsafeDetail ??= "PDF contains /JavaScript dictionary.";
        }

        if (element.TryGetProperty("/Subtype", out var subEl) && subEl.ValueKind == JsonValueKind.String &&
            string.Equals(subEl.GetString(), "/RichMedia", StringComparison.OrdinalIgnoreCase))
        {
            hasUnsafeActions = true;
            unsafeDetail ??= "PDF contains /RichMedia annotation.";
        }

        if (element.TryGetProperty("/S", out var sEl) && sEl.ValueKind == JsonValueKind.String)
        {
            var actionType = sEl.GetString() ?? string.Empty;
            if (UnsafeActionTypes.Contains(actionType))
            {
                hasUnsafeActions = true;
                unsafeDetail ??= $"PDF contains unsafe executable action '{actionType}'.";
            }
        }

        if (element.TryGetProperty("/FT", out var ftEl) && ftEl.ValueKind == JsonValueKind.String &&
            string.Equals(ftEl.GetString(), "/Sig", StringComparison.Ordinal))
        {
            hasAcroForm = true;
            if (element.TryGetProperty("/V", out var vEl) && IsPopulatedSignatureValue(vEl, objMap))
            {
                hasPopulatedSig = true;
            }
            else
            {
                hasEmptySig = true;
            }
        }

        foreach (var child in element.EnumerateObject())
        {
            if (child.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                ScanElementForUnsafeAndSig(child.Value, objMap, ref hasEmbeddedFiles, ref hasUnsafeActions, ref unsafeDetail, ref hasAcroForm, ref hasPopulatedSig, ref hasEmptySig);
            }
        }
    }

    private static bool IsPopulatedSignatureValue(JsonElement vEl, JsonElement objMap)
    {
        JsonElement sigDict;
        if (vEl.ValueKind == JsonValueKind.String)
        {
            var refKey = $"obj:{vEl.GetString()}";
            if (!objMap.TryGetProperty(refKey, out var target) ||
                !target.TryGetProperty("value", out sigDict) ||
                sigDict.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
        }
        else if (vEl.ValueKind == JsonValueKind.Object)
        {
            sigDict = vEl;
        }
        else
        {
            return false;
        }

        var hasByteRange = sigDict.TryGetProperty("/ByteRange", out var brEl) &&
                           brEl.ValueKind == JsonValueKind.Array &&
                           brEl.GetArrayLength() == 4;
        var hasContents = sigDict.TryGetProperty("/Contents", out var cEl) &&
                          cEl.ValueKind == JsonValueKind.String &&
                          !string.IsNullOrWhiteSpace(cEl.GetString());

        return hasByteRange && hasContents;
    }

    private static PdfStructuralInspection InvalidInspection(int exitCode, string detail) =>
        new(false, PdfClassification.InvalidOrCorrupt, 0, false, false, false, false, false, false, exitCode, detail, []);

    private sealed record ProcessRunResult(
        int ExitCode,
        string StdOut,
        string StdErr,
        bool TimedOut,
        bool OutputLimitExceeded,
        bool WorkspaceLimitExceeded);

    private async Task<ProcessRunResult> RunProcessAsync(
        string executable,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        int maxStdOutBytes,
        int maxStdErrBytes,
        string? workspaceMonitorDir,
        long sourceBytesForWorkspace,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = new Process { StartInfo = psi };
        process.Start();

        using var killCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timedOut = false;
        var workspaceExceeded = false;

        var stdOutTask = ReadStreamBoundedAsync(process.StandardOutput, maxStdOutBytes, () => CancelSafely(killCts), killCts.Token);
        var stdErrTask = ReadStreamBoundedAsync(process.StandardError, maxStdErrBytes, () => CancelSafely(killCts), killCts.Token);

        Task? workspaceMonitorTask = null;
        if (!string.IsNullOrWhiteSpace(workspaceMonitorDir))
        {
            workspaceMonitorTask = Task.Run(async () =>
            {
                var pollMs = Math.Max(10, _options.WorkspacePollIntervalMs);
                while (!killCts.Token.IsCancellationRequested && !process.HasExited)
                {
                    try
                    {
                        var dirBytes = Directory.Exists(workspaceMonitorDir)
                            ? Directory.GetFiles(workspaceMonitorDir).Sum(f => new FileInfo(f).Length)
                            : 0L;
                        if (sourceBytesForWorkspace + dirBytes > _options.MaxTempWorkspaceBytes)
                        {
                            workspaceExceeded = true;
                            killCts.Cancel();
                            break;
                        }
                        await Task.Delay(pollMs, killCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // Ignore transient file-stat race while subprocess writes temp files.
                    }
                }
            }, CancellationToken.None);
        }

        using var timeoutTimer = new Timer(_ =>
        {
            timedOut = true;
            try { killCts.Cancel(); } catch { }
        }, null, timeout, Timeout.InfiniteTimeSpan);

        try
        {
            await process.WaitForExitAsync(killCts.Token);
        }
        catch (OperationCanceledException)
        {
            await KillProcessTreeAndWaitAsync(process);
        }
        finally
        {
            try { killCts.Cancel(); } catch { }
            if (workspaceMonitorTask is not null)
            {
                try { await workspaceMonitorTask; } catch { }
            }
        }

        var (stdOut, outExceeded) = await stdOutTask;
        var (stdErr, errExceeded) = await stdErrTask;

        if ((outExceeded || errExceeded) && !process.HasExited)
        {
            await KillProcessTreeAndWaitAsync(process);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return new ProcessRunResult(
            process.HasExited ? process.ExitCode : -1,
            stdOut,
            stdErr,
            timedOut,
            outExceeded || errExceeded,
            workspaceExceeded);
    }

    private static async Task KillProcessTreeAndWaitAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may have exited concurrently.
        }

        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(waitCts.Token);
        }
        catch
        {
            // Best-effort wait up to 5s.
        }
    }

    private static void CancelSafely(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task<(string Text, bool Exceeded)> ReadStreamBoundedAsync(
        StreamReader reader,
        int maxBytes,
        Action? onLimitExceeded,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        var totalCharsApproxBytes = 0;

        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (read == 0)
                {
                    return (sb.ToString(), false);
                }

                totalCharsApproxBytes += Encoding.UTF8.GetByteCount(buffer, 0, read);
                if (totalCharsApproxBytes > maxBytes)
                {
                    onLimitExceeded?.Invoke();
                    return (sb.ToString(), true);
                }

                sb.Append(buffer, 0, read);
            }
        }
        catch (OperationCanceledException)
        {
            return (sb.ToString(), false);
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexStringLower(hash);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string TrimDetail(string stderr, string stdout)
    {
        var text = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        text = text.Trim();
        return text.Length > 300 ? text[..300] + "..." : text;
    }

    public void Dispose() => _concurrencyGate.Dispose();
}
