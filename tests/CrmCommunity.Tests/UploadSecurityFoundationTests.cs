using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Security;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace CrmCommunity.Tests;

public sealed class UploadSecurityFoundationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "resourcelab-1c-" + Guid.NewGuid().ToString("N"));
    private readonly string _webRoot = Path.Combine(Path.GetTempPath(), "resourcelab-wwwroot-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        if (Directory.Exists(_webRoot))
        {
            Directory.Delete(_webRoot, recursive: true);
        }
    }

    [Fact]
    public void LocalWorkspaceManager_CreatesAreas_RejectsWwwrootAndTraversal()
    {
        var manager = new LocalWorkspaceManager(_tempRoot, _webRoot);

        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "uploads")));
        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "processing")));
        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "quarantine")));

        Assert.Throws<InvalidOperationException>(() =>
            new LocalWorkspaceManager(Path.Combine(_webRoot, "uploads"), _webRoot));

        Assert.Throws<ArgumentException>(() => manager.GetUploadSourcePath("../escape"));
        Assert.Throws<ArgumentException>(() => manager.GetProcessingOutputDirectory("job/1"));

        var srcPath = manager.GetUploadSourcePath("up-01");
        File.WriteAllText(srcPath, "suspect");
        var quarantinePath = manager.MoveToQuarantine("up-01");

        Assert.False(File.Exists(srcPath));
        Assert.True(File.Exists(quarantinePath));

        var srcPath2 = manager.GetUploadSourcePath("up-02");
        File.WriteAllText(srcPath2, "clean");
        manager.CleanupUpload("up-02");
        Assert.False(File.Exists(srcPath2));
    }

    [Fact]
    public void FileSignatureInspector_DetectsValidFormats_AndRejectsSpoofedFiles()
    {
        var inspector = new FileSignatureInspector();

        // PNG signature
        using var png = new MemoryStream([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);
        var pngType = inspector.Inspect(png);
        Assert.NotNull(pngType);
        Assert.Equal(ResourceObjectType.Images, pngType.ResourceType);
        Assert.Equal("image/png", pngType.MediaType);

        // WebP signature
        using var webp = new MemoryStream("RIFF\x24\x00\x00\x00WEBPVP8 "u8.ToArray());
        var webpType = inspector.Inspect(webp);
        Assert.NotNull(webpType);
        Assert.Equal("image/webp", webpType.MediaType);

        // PDF signature
        using var pdf = new MemoryStream("%PDF-1.7\n1 0 obj\n"u8.ToArray());
        var pdfType = inspector.Inspect(pdf);
        Assert.NotNull(pdfType);
        Assert.Equal(ResourceObjectType.Documents, pdfType.ResourceType);
        Assert.Equal("application/pdf", pdfType.MediaType);

        // MP4 signature (ftypisom)
        using var mp4 = new MemoryStream([0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m']);
        var mp4Type = inspector.Inspect(mp4);
        Assert.NotNull(mp4Type);
        Assert.Equal(ResourceObjectType.Videos, mp4Type.ResourceType);
        Assert.Equal("video/mp4", mp4Type.MediaType);

        // Spoofed plain text / MZ executable pretending to be image/pdf
        using var textSpoof = new MemoryStream("not really a png"u8.ToArray());
        Assert.Null(inspector.Inspect(textSpoof));

        using var exeSpoof = new MemoryStream([0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00]);
        Assert.Null(inspector.Inspect(exeSpoof));
    }

    [Fact]
    public async Task UploadIngestService_StreamsSha256_AndRejectsEmptyOrOversizedWithoutLeftovers()
    {
        var workspace = new LocalWorkspaceManager(_tempRoot, _webRoot);
        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Clean));

        var opts = Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions
        {
            RootPath = _tempRoot,
            MaxImageSizeBytes = 32,
            MaxUploadSizeBytes = 64
        });

        var service = new UploadIngestService(workspace, new FileSignatureInspector(), scanner, opts);

        // Empty rejected
        await using var empty = new MemoryStream([]);
        var emptyResult = await service.IngestAsync(empty);
        Assert.Equal(UploadIngestStatus.RejectedEmpty, emptyResult.Status);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_tempRoot, "uploads")));

        // Oversized (> MaxImageSizeBytes=32) rejected
        var bigPng = new byte[40];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bigPng, 0);
        await using var bigStream = new MemoryStream(bigPng);
        var bigResult = await service.IngestAsync(bigStream);
        Assert.Equal(UploadIngestStatus.RejectedTooLarge, bigResult.Status);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_tempRoot, "uploads")));

        // Valid PNG accepted with exact SHA-256
        var validPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02 };
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(validPng));
        await using var validStream = new MemoryStream(validPng);
        var okResult = await service.IngestAsync(validStream);

        Assert.Equal(UploadIngestStatus.Accepted, okResult.Status);
        Assert.Equal(expectedHash, okResult.SourceSha256);
        Assert.Equal(validPng.Length, okResult.SizeBytes);
        Assert.True(File.Exists(okResult.SourcePath));
    }

    [Fact]
    public async Task UploadIngestService_FailClosedOnInfectedOrUnavailableScanner()
    {
        var workspace = new LocalWorkspaceManager(_tempRoot, _webRoot);
        var scanner = Substitute.For<IMalwareScanner>();
        var opts = Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions { RootPath = _tempRoot });
        var service = new UploadIngestService(workspace, new FileSignatureInspector(), scanner, opts);

        var pdfBytes = "%PDF-1.7\n%clean-header"u8.ToArray();

        // Infected -> quarantined
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Infected, "Eicar-Test-Signature"));

        await using var infectedStream = new MemoryStream(pdfBytes);
        var infectedRes = await service.IngestAsync(infectedStream);
        Assert.Equal(UploadIngestStatus.RejectedMalwareDetected, infectedRes.Status);
        Assert.Null(infectedRes.SourcePath);
        Assert.True(File.Exists(workspace.GetQuarantinePayloadPath(infectedRes.UploadId)));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "uploads", infectedRes.UploadId)));

        // Unavailable / exception -> fail-closed & cleaned up
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("clamd unreachable"));

        await using var unavailStream = new MemoryStream(pdfBytes);
        var unavailRes = await service.IngestAsync(unavailStream);
        Assert.Equal(UploadIngestStatus.RejectedScannerUnavailable, unavailRes.Status);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "uploads", unavailRes.UploadId)));
    }

    [Fact]
    public async Task ClamAvMalwareScanner_ParsesInstreamResponses_AndFailsClosedWhenUnreachable()
    {
        var workspace = new LocalWorkspaceManager(_tempRoot, _webRoot);
        var samplePath = workspace.GetUploadSourcePath("clam-test");
        await File.WriteAllBytesAsync(samplePath, "hello clam"u8.ToArray());

        // Loopback TCP stub simulating clamd zINSTREAM protocol
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var scanner = new ClamAvMalwareScanner(Microsoft.Extensions.Options.Options.Create(new MalwareScannerOptions
        {
            Host = "127.0.0.1",
            Port = port,
            TimeoutSeconds = 5
        }));

        // 1. Clean response
        var serverTask1 = HandleSingleClamdRequestAsync(listener, "stream: OK\0");
        var res1 = await scanner.ScanFileAsync(samplePath);
        await serverTask1;
        Assert.Equal(MalwareScanVerdict.Clean, res1.Verdict);

        // 2. Infected response
        var serverTask2 = HandleSingleClamdRequestAsync(listener, "stream: Eicar-Test-Signature FOUND\0");
        var res2 = await scanner.ScanFileAsync(samplePath);
        await serverTask2;
        Assert.Equal(MalwareScanVerdict.Infected, res2.Verdict);
        Assert.Equal("Eicar-Test-Signature", res2.SignatureName);

        listener.Stop();

        // 3. Unreachable port -> Unavailable (fail-closed)
        var res3 = await scanner.ScanFileAsync(samplePath);
        Assert.Equal(MalwareScanVerdict.Unavailable, res3.Verdict);
    }

    private static async Task HandleSingleClamdRequestAsync(TcpListener listener, string reply)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        var buf = new byte[4096];
        // Drain until client sends 0-length terminator or closes
        while (true)
        {
            var read = await stream.ReadAsync(buf);
            if (read == 0)
            {
                break;
            }
            if (read >= 4 && buf[read - 4] == 0 && buf[read - 3] == 0 && buf[read - 2] == 0 && buf[read - 1] == 0)
            {
                break;
            }
        }
        var replyBytes = Encoding.UTF8.GetBytes(reply);
        await stream.WriteAsync(replyBytes);
        await stream.FlushAsync();
    }
}
