using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.Document;

namespace CrmCommunity.Tests;

public sealed class PdfDocumentProcessorTests : IDisposable
{
    private readonly string _tempRoot;

    public PdfDocumentProcessorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-3a-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void DocumentProcessingOptions_DefaultsAndPolicyResolution_3A_U1()
    {
        var opts = new DocumentProcessingOptions();
        Assert.Equal(DocumentProcessingOptions.LosslessProfileId, opts.ProfileId);
        Assert.Equal(50L * 1024 * 1024, opts.MaxDocumentSizeBytes);
        Assert.Equal(500, opts.MaxPages);
        Assert.Equal(30, opts.QpdfTimeoutSeconds);
        Assert.Equal(60, opts.GhostscriptTimeoutSeconds);
        Assert.Equal(2, opts.MaxConcurrentJobs);
        Assert.Equal(150L * 1024 * 1024, opts.MaxTempWorkspaceBytes);
        Assert.Equal(32 * 1024 * 1024, opts.MaxQpdfJsonOutputBytes);
        Assert.Equal(256 * 1024, opts.MaxSubprocessLogBytes);

        Assert.Equal(DocumentProcessingPolicy.Preserve, DocumentProcessingOptions.ResolvePolicy(DocumentProcessingOptions.PreserveProfileId));
        Assert.Equal(DocumentProcessingPolicy.Lossless, DocumentProcessingOptions.ResolvePolicy(DocumentProcessingOptions.LosslessProfileId));
        Assert.Equal(DocumentProcessingPolicy.Balanced, DocumentProcessingOptions.ResolvePolicy(DocumentProcessingOptions.BalancedProfileId));
        Assert.Throws<ArgumentException>(() => DocumentProcessingOptions.ResolvePolicy("doc-unknown-v9"));
    }

    [EnvFact("RUN_PDF_TOOL_TESTS")]
    public async Task InspectAndProcess_MandatoryPreserve_CoversSignedFormAndEmptySigOnDisk_REV_3A_01()
    {
        var dsDir = ResolveSlice03DatasetDir();
        using var processor = CreateProcessor();

        var emptySigPath = Path.Combine(_tempRoot, "empty-sig-preserve.pdf");
        WriteMinimalPdfWithEmptySigField(emptySigPath);

        var cases = new (string Path, PdfClassification ExpectedClass, int ExpectedPages)[]
        {
            (Path.Combine(dsDir, "doc05.pdf"), PdfClassification.Signed, 13),
            (Path.Combine(dsDir, "ex-01.pdf"), PdfClassification.UnsignedInteractiveForm, 6),
            (emptySigPath, PdfClassification.EmptySignatureField, 1)
        };

        foreach (var (filePath, expectedClass, expectedPages) in cases)
        {
            var sourceSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(filePath)));

            foreach (var policy in new[] { DocumentProcessingPolicy.Preserve, DocumentProcessingPolicy.Lossless, DocumentProcessingPolicy.Balanced })
            {
                var outDir = Path.Combine(_tempRoot, $"preserve-{expectedClass}-{policy}");
                var res = await processor.ProcessAsync(filePath, outDir, policy);

                Assert.True(res.IsSuccess, res.FailureReason);
                Assert.True(res.IsPreserved);
                Assert.False(res.OptimizationSubprocessExecuted);
                Assert.Equal(expectedClass, res.Classification);
                Assert.Equal(expectedPages, res.PageCount);
                Assert.Equal(sourceSha, res.OutputHashSha256);

                // Verify actual canonical file bytes on disk match source SHA-256
                Assert.True(File.Exists(res.OutputFilePath));
                var actualDiskBytes = await File.ReadAllBytesAsync(res.OutputFilePath!);
                var actualDiskSha = Convert.ToHexStringLower(SHA256.HashData(actualDiskBytes));
                Assert.Equal(sourceSha, actualDiskSha);
            }
        }
    }

    [EnvFact("RUN_PDF_TOOL_TESTS")]
    public async Task InspectAndProcess_DatasetMixAndDoc02BalancedSmoke_REV_3A_02_05()
    {
        var dsDir = ResolveSlice03DatasetDir();
        using var processor = CreateProcessor();

        // doc03.pdf -> structural warning exit code 3 -> rejected
        var doc03 = Path.Combine(dsDir, "doc03.pdf");
        var i3 = await processor.InspectAsync(doc03);
        Assert.False(i3.IsValid);
        Assert.Equal(3, i3.QpdfExitCode);
        Assert.Equal(PdfClassification.InvalidOrCorrupt, i3.Classification);

        // doc03-valid.pdf -> clean Mixed PDF (3 pages, Ordinary, valid geometry)
        var doc03Valid = Path.Combine(dsDir, "doc03-valid.pdf");
        var i3v = await processor.InspectAsync(doc03Valid);
        Assert.True(i3v.IsValid, i3v.Detail);
        Assert.Equal(0, i3v.QpdfExitCode);
        Assert.Equal(PdfClassification.Ordinary, i3v.Classification);
        Assert.Equal(3, i3v.PageCount);
        Assert.NotNull(i3v.PageGeometries);
        Assert.Equal(3, i3v.PageGeometries!.Count);

        var mixedLossless = await processor.ProcessAsync(doc03Valid, Path.Combine(_tempRoot, "out-mixed-lossless"), DocumentProcessingPolicy.Lossless);
        Assert.True(mixedLossless.IsSuccess, mixedLossless.FailureReason);
        Assert.Equal(3, mixedLossless.PageCount);

        // doc02.pdf (20.57 MB scanned PDF) smoke test with Balanced (Ghostscript)
        var doc02 = Path.Combine(dsDir, "doc02.pdf");
        var i2 = await processor.InspectAsync(doc02);
        Assert.True(i2.IsValid, i2.Detail);
        Assert.Equal(20, i2.PageCount);

        var balancedDoc02 = await processor.ProcessAsync(doc02, Path.Combine(_tempRoot, "out-doc02-balanced"), DocumentProcessingPolicy.Balanced);
        Assert.True(balancedDoc02.IsSuccess, balancedDoc02.FailureReason);
        Assert.True(balancedDoc02.OptimizationSubprocessExecuted);
        Assert.Equal(20, balancedDoc02.PageCount);
        Assert.True(File.Exists(balancedDoc02.OutputFilePath));

        var outInsp = await processor.InspectAsync(balancedDoc02.OutputFilePath!);
        Assert.True(outInsp.IsValid, outInsp.Detail);
        Assert.Equal(20, outInsp.PageCount);
        Assert.Equal(i2.PageGeometries!.Count, outInsp.PageGeometries!.Count);
    }

    [EnvFact("RUN_PDF_TOOL_TESTS")]
    public async Task InspectAndProcess_ActionChainsStreamsAndResourceGuards_REV_3A_03_04()
    {
        var dsDir = ResolveSlice03DatasetDir();
        var doc01 = Path.Combine(dsDir, "doc01.pdf");
        using var processor = CreateProcessor();

        // 1. Safe internal navigation (/GoTo + array destination) -> ACCEPTED as Ordinary
        var safeNavPdf = Path.Combine(_tempRoot, "safe-nav.pdf");
        WriteMinimalPdf(safeNavPdf, extraCatalogEntries: "/OpenAction << /Type /Action /S /GoTo /D [3 0 R /Fit] >>");
        var safeInsp = await processor.InspectAsync(safeNavPdf);
        Assert.True(safeInsp.IsValid, safeInsp.Detail);
        Assert.Equal(PdfClassification.Ordinary, safeInsp.Classification);

        // 2. Unsafe action inside /Next chain -> REJECTED
        var chainJsPdf = Path.Combine(_tempRoot, "unsafe-chain.pdf");
        WriteMinimalPdf(chainJsPdf, extraCatalogEntries: "/OpenAction << /Type /Action /S /GoTo /D [3 0 R /Fit] /Next << /Type /Action /S /Launch /F (calc.exe) >> >>");
        var chainRes = await processor.ProcessAsync(chainJsPdf, Path.Combine(_tempRoot, "out-chain"), DocumentProcessingPolicy.Preserve);
        Assert.False(chainRes.IsSuccess);
        Assert.Equal(PdfClassification.UnsafeActionOrEmbeddedFile, chainRes.Classification);

        // 3. EmbeddedFile stream dictionary -> REJECTED
        var embStreamPdf = Path.Combine(_tempRoot, "embedded-stream.pdf");
        WriteMinimalPdfWithEmbeddedStream(embStreamPdf);
        var embStreamRes = await processor.ProcessAsync(embStreamPdf, Path.Combine(_tempRoot, "out-emb-stream"), DocumentProcessingPolicy.Preserve);
        Assert.False(embStreamRes.IsSuccess);
        Assert.Equal(PdfClassification.UnsafeActionOrEmbeddedFile, embStreamRes.Classification);

        // 4. Encrypted PDF -> Encrypted
        var encPath = Path.Combine(_tempRoot, "encrypted.pdf");
        await RunQpdfHelperAsync(["--encrypt", "user123", "owner123", "256", "--", doc01, encPath]);
        var encRes = await processor.ProcessAsync(encPath, Path.Combine(_tempRoot, "out-enc"), DocumentProcessingPolicy.Preserve);
        Assert.False(encRes.IsSuccess);
        Assert.Equal(PdfClassification.Encrypted, encRes.Classification);

        // 5. Corrupt/truncated PDF -> InvalidOrCorrupt
        var raw = await File.ReadAllBytesAsync(doc01);
        var corruptPath = Path.Combine(_tempRoot, "corrupt.pdf");
        await File.WriteAllBytesAsync(corruptPath, raw[..(raw.Length / 4)]);
        var corruptRes = await processor.ProcessAsync(corruptPath, Path.Combine(_tempRoot, "out-corrupt"), DocumentProcessingPolicy.Lossless);
        Assert.False(corruptRes.IsSuccess);
        Assert.Equal(PdfClassification.InvalidOrCorrupt, corruptRes.Classification);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "out-corrupt")));

        // 6. Standalone InspectAsync enforces MaxDocumentSizeBytes
        using var tinySizeProcessor = CreateProcessor(o => o.MaxDocumentSizeBytes = 1024);
        var sizeInsp = await tinySizeProcessor.InspectAsync(doc01);
        Assert.False(sizeInsp.IsValid);
        Assert.Contains("outside allowed bounds", sizeInsp.Detail, StringComparison.OrdinalIgnoreCase);

        // 7. MaxTempWorkspaceBytes enforced on Preserve path too
        using var tinyWsProcessor = CreateProcessor(o => o.MaxTempWorkspaceBytes = 100_000);
        var wsOutDir = Path.Combine(_tempRoot, "out-ws-preserve");
        var wsRes = await tinyWsProcessor.ProcessAsync(doc01, wsOutDir, DocumentProcessingPolicy.Preserve);
        Assert.False(wsRes.IsSuccess);
        Assert.Contains("MaxTempWorkspaceBytes", wsRes.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(wsOutDir));

        // 8. Cancellation cleans up partial outputs cleanly
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelOut = Path.Combine(_tempRoot, "out-cancel");
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            processor.ProcessAsync(doc01, cancelOut, DocumentProcessingPolicy.Lossless, cts.Token));
        Assert.False(Directory.Exists(cancelOut));
    }

    private static string ResolveQpdfPath() =>
        Environment.GetEnvironmentVariable("QPDF_PATH")
        ?? (File.Exists(@"C:\Program Files\qpdf\bin\qpdf.exe") ? @"C:\Program Files\qpdf\bin\qpdf.exe" : "qpdf");

    private static string ResolveGsPath() =>
        Environment.GetEnvironmentVariable("GS_PATH")
        ?? (File.Exists(@"C:\Program Files\gs\gs10.08.1\bin\gswin64c.exe") ? @"C:\Program Files\gs\gs10.08.1\bin\gswin64c.exe" : "gswin64c");

    private static PdfDocumentProcessor CreateProcessor(Action<DocumentProcessingOptions>? configure = null)
    {
        var opts = new DocumentProcessingOptions
        {
            QpdfExecutablePath = ResolveQpdfPath(),
            GhostscriptExecutablePath = ResolveGsPath()
        };
        configure?.Invoke(opts);
        return new PdfDocumentProcessor(Microsoft.Extensions.Options.Options.Create(opts));
    }

    private static string ResolveSlice03DatasetDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "test-assets", "slice03");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate test-assets/slice03.");
    }

    private static async Task RunQpdfHelperAsync(IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo { FileName = ResolveQpdfPath(), RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"qpdf helper failed: {await p.StandardError.ReadToEndAsync()}");
    }

    internal static void WriteMinimalPdf(string path, string extraCatalogEntries = "")
    {
        var objects = new[]
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R " + extraCatalogEntries + " >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> >>\nendobj\n"
        };
        WritePdfFromObjects(path, objects);
    }

    private static void WriteMinimalPdfWithEmptySigField(string path)
    {
        var objects = new[]
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] >> >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> /Annots [4 0 R] >>\nendobj\n",
            "4 0 obj\n<< /Type /Annot /Subtype /Widget /FT /Sig /T (EmptySig1) /Rect [10 10 100 40] /P 3 0 R >>\nendobj\n"
        };
        WritePdfFromObjects(path, objects);
    }

    internal static void WriteMinimalPdfWithEmbeddedStream(string path)
    {
        var objects = new[]
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R /Names << /Dests 4 0 R >> >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> >>\nendobj\n",
            "4 0 obj\n<< /Type /EmbeddedFile /Length 5 >>\nstream\nhello\nendstream\nendobj\n"
        };
        WritePdfFromObjects(path, objects);
    }

    private static void WritePdfFromObjects(string path, string[] objects)
    {
        var sb = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach (var obj in objects)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append(obj);
        }
        var xrefOffset = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var off in offsets)
        {
            sb.Append($"{off:D10} 00000 n \n");
        }
        sb.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(sb.ToString()));
    }
}
