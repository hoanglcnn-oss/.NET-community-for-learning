using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing;

public sealed class PdfDocumentProcessor(IOptions<DocumentProcessingOptions> options) : IDocumentProcessor, IDisposable
{
    private const string PdfContentType = "application/pdf";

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

    public async Task<PdfStructuralInspection> InspectAsync(
        string sourceFilePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return InvalidInspection(-1, "Source PDF file does not exist.");
        }

        var check = await RunProcessAsync(
            _options.QpdfExecutablePath,
            ["--check", sourceFilePath],
            TimeSpan.FromSeconds(_options.QpdfTimeoutSeconds),
            cancellationToken);

        if (check.TimedOut)
        {
            return InvalidInspection(-1, $"qpdf --check timed out after {_options.QpdfTimeoutSeconds}s.");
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
                    Detail: "Encrypted PDF is rejected by PoC policy because full structural/content inspection cannot be guaranteed.");
            }

            var reason = check.ExitCode == 3
                ? $"PDF required recovery or produced structural warnings (qpdf exit code 3): {TrimDetail(check.StdErr, check.StdOut)}"
                : $"PDF failed structural validation (qpdf exit code {check.ExitCode}): {TrimDetail(check.StdErr, check.StdOut)}";
            return InvalidInspection(check.ExitCode, reason);
        }

        var jsonRun = await RunProcessAsync(
            _options.QpdfExecutablePath,
            ["--json", "--json-stream-data=none", sourceFilePath],
            TimeSpan.FromSeconds(_options.QpdfTimeoutSeconds),
            cancellationToken);

        if (jsonRun.TimedOut || jsonRun.ExitCode != 0)
        {
            return InvalidInspection(
                jsonRun.ExitCode,
                $"qpdf --json failed (exit {jsonRun.ExitCode}): {TrimDetail(jsonRun.StdErr, jsonRun.StdOut)}");
        }

        return ParseQpdfJson(jsonRun.StdOut, check.ExitCode);
    }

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
            var inspection = await InspectAsync(sourceFilePath, cancellationToken);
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

            Directory.CreateDirectory(outputDirectory);
            var finalPath = Path.Combine(outputDirectory, "final.pdf");
            var sourceHash = await ComputeSha256Async(sourceFilePath, cancellationToken);

            // Mandatory Preserve for Signed PDFs regardless of requested policy (Lossless/Balanced)
            if (inspection.Classification == PdfClassification.Signed || policy == DocumentProcessingPolicy.Preserve)
            {
                File.Copy(sourceFilePath, finalPath, overwrite: true);
                createdFiles.Add(finalPath);

                var reason = inspection.Classification == PdfClassification.Signed
                    ? "Mandatory Preserve: populated digital signature detected; optimization subprocess skipped."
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
                    Inspection: inspection);
            }

            var candidatePath = Path.Combine(outputDirectory, "candidate.pdf");
            createdFiles.Add(candidatePath);

            ProcessRunResult optRun;
            if (policy == DocumentProcessingPolicy.Lossless)
            {
                optRun = await RunProcessAsync(
                    _options.QpdfExecutablePath,
                    ["--object-streams=generate", "--recompress-flate", "--compression-level=9", sourceFilePath, candidatePath],
                    TimeSpan.FromSeconds(_options.QpdfTimeoutSeconds),
                    cancellationToken);
            }
            else
            {
                // Balanced (Experimental Ghostscript, -dSAFER mandatory)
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
                    cancellationToken);
            }

            var candidateValid = false;
            long candidateSize = 0;
            string fallbackReason = string.Empty;

            if (optRun.TimedOut)
            {
                fallbackReason = $"{policy} optimization timed out; falling back to preserved source.";
            }
            else if (optRun.ExitCode != 0 || !File.Exists(candidatePath))
            {
                fallbackReason = $"{policy} optimization failed (exit {optRun.ExitCode}); falling back to preserved source.";
            }
            else
            {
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
                    var candInspection = await InspectAsync(candidatePath, cancellationToken);
                    if (!candInspection.IsValid || candInspection.PageCount != inspection.PageCount)
                    {
                        fallbackReason = $"Optimized candidate failed integrity/page-count verification (valid={candInspection.IsValid}, pages={candInspection.PageCount}/{inspection.PageCount}); preserved source.";
                    }
                    else
                    {
                        candidateValid = true;
                    }
                }
            }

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
                    DecisionReason: $"{policy} optimization reduced size from {sourceLength} B to {candidateSize} B and passed qpdf structural/page-count verification.",
                    Inspection: inspection);
            }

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
                Detail: "Encrypted PDF is rejected by PoC policy because full structural/content inspection cannot be guaranteed.");
        }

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

        if (root.TryGetProperty("qpdf", out var qpdfArr) &&
            qpdfArr.ValueKind == JsonValueKind.Array &&
            qpdfArr.GetArrayLength() >= 2 &&
            qpdfArr[1].ValueKind == JsonValueKind.Object)
        {
            var objMap = qpdfArr[1];
            foreach (var prop in objMap.EnumerateObject())
            {
                if (!prop.Value.TryGetProperty("value", out var val))
                {
                    continue;
                }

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
                Detail: unsafeDetail ?? "PDF contains embedded files or active/unsafe content rejected by PoC policy.");
        }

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
            Detail: null);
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
            (element.TryGetProperty("/Type", out var tEl) && tEl.ValueKind == JsonValueKind.String && tEl.GetString() == "/Filespec" && element.TryGetProperty("/EF", out _)))
        {
            hasEmbeddedFiles = true;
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
        new(false, PdfClassification.InvalidOrCorrupt, 0, false, false, false, false, false, false, exitCode, detail);

    private sealed record ProcessRunResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

    private static async Task<ProcessRunResult> RunProcessAsync(
        string executable,
        IReadOnlyList<string> args,
        TimeSpan timeout,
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

        var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            return new ProcessRunResult(process.ExitCode, await stdOutTask, await stdErrTask, TimedOut: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return new ProcessRunResult(-1, string.Empty, "Process timed out.", TimedOut: true);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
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
