using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing;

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

        Assert.Equal(DocumentProcessingPolicy.Preserve, DocumentProcessingOptions.ResolvePolicy(DocumentProcessingOptions.PreserveProfileId));
        Assert.Equal(DocumentProcessingPolicy.Lossless, DocumentProcessingOptions.ResolvePolicy(DocumentProcessingOptions.LosslessProfileId));
        Assert.Equal(DocumentProcessingPolicy.Balanced, DocumentProcessingOptions.ResolvePolicy(DocumentProcessingOptions.BalancedProfileId));
        Assert.Throws<ArgumentException>(() => DocumentProcessingOptions.ResolvePolicy("doc-unknown-v9"));
    }

    [EnvFact("RUN_PDF_TOOL_TESTS")]
    public async Task InspectAndProcess_DatasetClassificationsAndMandatorySignedPreserve_3A_I1()
    {
        var dsDir = ResolveSlice03DatasetDir();
        using var processor = CreateProcessor();

        // doc01.pdf -> Ordinary
        var doc01 = Path.Combine(dsDir, "doc01.pdf");
        var i1 = await processor.InspectAsync(doc01);
        Assert.True(i1.IsValid, i1.Detail);
        Assert.Equal(PdfClassification.Ordinary, i1.Classification);
        Assert.Equal(13, i1.PageCount);

        // doc03.pdf has broken linearization hint table -> qpdf --check returns exit code 3 (warnings/recovery) -> rejected per policy #5
        var doc03 = Path.Combine(dsDir, "doc03.pdf");
        var i3 = await processor.InspectAsync(doc03);
        Assert.False(i3.IsValid);
        Assert.Equal(3, i3.QpdfExitCode);
        Assert.Equal(PdfClassification.InvalidOrCorrupt, i3.Classification);

        // doc04.pdf -> Ordinary, clean valid PDF
        var doc04 = Path.Combine(dsDir, "doc04.pdf");
        var i4 = await processor.InspectAsync(doc04);
        Assert.True(i4.IsValid, i4.Detail);
        Assert.Equal(PdfClassification.Ordinary, i4.Classification);
        Assert.Equal(8, i4.PageCount);

        // ex-01.pdf -> UnsignedInteractiveForm (not Signed!)
        var ex01 = Path.Combine(dsDir, "ex-01.pdf");
        var iEx = await processor.InspectAsync(ex01);
        Assert.True(iEx.IsValid, iEx.Detail);
        Assert.Equal(PdfClassification.UnsignedInteractiveForm, iEx.Classification);
        Assert.False(iEx.HasPopulatedSignature);

        // doc05.pdf -> Signed -> Mandatory Preserve even under Lossless & Balanced
        var doc05 = Path.Combine(dsDir, "doc05.pdf");
        var i5 = await processor.InspectAsync(doc05);
        Assert.True(i5.IsValid, i5.Detail);
        Assert.Equal(PdfClassification.Signed, i5.Classification);
        Assert.True(i5.HasPopulatedSignature);

        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(doc05)));

        foreach (var policy in new[] { DocumentProcessingPolicy.Preserve, DocumentProcessingPolicy.Lossless, DocumentProcessingPolicy.Balanced })
        {
            var res = await processor.ProcessAsync(doc05, Path.Combine(_tempRoot, $"out-signed-{policy}"), policy);
            Assert.True(res.IsSuccess, res.FailureReason);
            Assert.True(res.IsPreserved);
            Assert.False(res.OptimizationSubprocessExecuted);
            Assert.Equal(PdfClassification.Signed, res.Classification);
            Assert.Equal(expectedSha, res.OutputHashSha256);
        }
    }

    [EnvFact("RUN_PDF_TOOL_TESTS")]
    public async Task InspectAndProcess_SyntheticSecurityAndLimits_3A_I2()
    {
        var dsDir = ResolveSlice03DatasetDir();
        var doc01 = Path.Combine(dsDir, "doc01.pdf");
        using var processor = CreateProcessor();

        // 1. Corrupt / truncated PDF
        var raw = await File.ReadAllBytesAsync(doc01);
        var corruptPath = Path.Combine(_tempRoot, "corrupt.pdf");
        await File.WriteAllBytesAsync(corruptPath, raw[..(raw.Length / 4)]);
        var corruptRes = await processor.ProcessAsync(corruptPath, Path.Combine(_tempRoot, "out-corrupt"), DocumentProcessingPolicy.Lossless);
        Assert.False(corruptRes.IsSuccess);
        Assert.Equal(PdfClassification.InvalidOrCorrupt, corruptRes.Classification);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "out-corrupt")));

        // 2. Encrypted PDF (via qpdf --encrypt)
        var encPath = Path.Combine(_tempRoot, "encrypted.pdf");
        await RunQpdfHelperAsync(["--encrypt", "user123", "owner123", "256", "--", doc01, encPath]);
        var encRes = await processor.ProcessAsync(encPath, Path.Combine(_tempRoot, "out-enc"), DocumentProcessingPolicy.Preserve);
        Assert.False(encRes.IsSuccess);
        Assert.Equal(PdfClassification.Encrypted, encRes.Classification);

        // 3. Embedded file PDF (via qpdf --add-attachment)
        var attachTxt = Path.Combine(_tempRoot, "payload.txt");
        await File.WriteAllTextAsync(attachTxt, "embedded-test");
        var embPath = Path.Combine(_tempRoot, "embedded.pdf");
        await RunQpdfHelperAsync([doc01, "--add-attachment", attachTxt, "--", embPath]);
        var embRes = await processor.ProcessAsync(embPath, Path.Combine(_tempRoot, "out-emb"), DocumentProcessingPolicy.Preserve);
        Assert.False(embRes.IsSuccess);
        Assert.Equal(PdfClassification.UnsafeActionOrEmbeddedFile, embRes.Classification);

        // 4. Synthetic PDF with /JavaScript OpenAction -> rejected
        var jsPdfPath = Path.Combine(_tempRoot, "unsafe-js.pdf");
        WriteMinimalPdf(jsPdfPath, extraCatalogEntries: "/OpenAction << /Type /Action /S /JavaScript /JS (void 0;) >>");
        var jsRes = await processor.ProcessAsync(jsPdfPath, Path.Combine(_tempRoot, "out-js"), DocumentProcessingPolicy.Preserve);
        Assert.False(jsRes.IsSuccess);
        Assert.True(jsRes.Classification == PdfClassification.UnsafeActionOrEmbeddedFile, $"Expected UnsafeActionOrEmbeddedFile, got {jsRes.Classification}: {jsRes.FailureReason}");

        // 5. Synthetic PDF with Empty Signature Field (/FT /Sig without /V) -> EmptySignatureField
        var emptySigPath = Path.Combine(_tempRoot, "empty-sig.pdf");
        WriteMinimalPdfWithEmptySigField(emptySigPath);
        var emptySigInsp = await processor.InspectAsync(emptySigPath);
        Assert.True(emptySigInsp.IsValid, emptySigInsp.Detail);
        Assert.Equal(PdfClassification.EmptySignatureField, emptySigInsp.Classification);
        Assert.True(emptySigInsp.HasEmptySignatureField);
        Assert.False(emptySigInsp.HasPopulatedSignature);

        // 6. MaxPages limit enforcement
        using var strictPageProcessor = CreateProcessor(o => o.MaxPages = 2);
        var pageLimitRes = await strictPageProcessor.ProcessAsync(doc01, Path.Combine(_tempRoot, "out-maxpages"), DocumentProcessingPolicy.Preserve);
        Assert.False(pageLimitRes.IsSuccess);
        Assert.Contains("page count", pageLimitRes.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [EnvFact("RUN_PDF_TOOL_TESTS")]
    public async Task ProcessAsync_LosslessAndBalanced_ValidatesOutputAndPreservesPageCount_3A_I3()
    {
        var dsDir = ResolveSlice03DatasetDir();
        var doc01 = Path.Combine(dsDir, "doc01.pdf");
        using var processor = CreateProcessor();

        var lossless = await processor.ProcessAsync(doc01, Path.Combine(_tempRoot, "out-lossless"), DocumentProcessingPolicy.Lossless);
        Assert.True(lossless.IsSuccess, lossless.FailureReason);
        Assert.True(lossless.OptimizationSubprocessExecuted);
        Assert.Equal(13, lossless.PageCount);
        Assert.True(File.Exists(lossless.OutputFilePath));

        var balanced = await processor.ProcessAsync(doc01, Path.Combine(_tempRoot, "out-balanced"), DocumentProcessingPolicy.Balanced);
        Assert.True(balanced.IsSuccess, balanced.FailureReason);
        Assert.True(balanced.OptimizationSubprocessExecuted);
        Assert.Equal(13, balanced.PageCount);
        Assert.True(File.Exists(balanced.OutputFilePath));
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

    private static void WriteMinimalPdf(string path, string extraCatalogEntries = "")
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
