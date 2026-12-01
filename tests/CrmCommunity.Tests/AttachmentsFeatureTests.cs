using System.IO.Compression;
using System.Text;
using CrmCommunity.Web.Common.Storage;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Features.Attachments;
using FileSignatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Tests;

public sealed class AttachmentsFeatureTests : IDisposable
{
    private readonly string _tempRoot;

    public AttachmentsFeatureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "crm-community-attach-tests-" + Guid.NewGuid().ToString("N"));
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
    public void AttachmentPolicy_Sanitizes_Path_And_Control_Chars()
    {
        var safe = AttachmentPolicy.SanitizeOriginalFileName(@"..\..\evil/dir/<script>""report"".pdf");
        Assert.Equal("scriptreport.pdf", safe);

        Assert.Equal("attachment", AttachmentPolicy.SanitizeOriginalFileName("   "));
        Assert.True(AttachmentPolicy.IsInlineImageContentType("image/png"));
        Assert.True(AttachmentPolicy.IsInlineImageContentType("image/webp"));
        Assert.False(AttachmentPolicy.IsInlineImageContentType("application/pdf"));
        Assert.False(AttachmentPolicy.IsInlineImageContentType("image/svg+xml"));
    }

    [Theory]
    [MemberData(nameof(ValidSignatureCases))]
    public void Validator_Accepts_Allowed_Extensions_With_Matching_MagicBytes(
        string fileName,
        byte[] contentBytes,
        string expectedMime)
    {
        var validator = CreateValidator();
        using var stream = new MemoryStream(contentBytes);

        var result = validator.Validate(fileName, contentBytes.Length, stream);

        Assert.True(result.IsValid, result.ErrorMessage);
        Assert.Equal(expectedMime, result.CanonicalContentType);
        Assert.Equal(0, stream.Position);
    }

    [Theory]
    [InlineData("xss.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>")]
    [InlineData("page.html", "<!DOCTYPE html><html><body>hi</body></html>")]
    [InlineData("page.htm", "<html></html>")]
    [InlineData("run.exe", "MZ")]
    public void Validator_Rejects_Disallowed_Extensions(string fileName, string rawContent)
    {
        var validator = CreateValidator();
        var bytes = Encoding.UTF8.GetBytes(rawContent);
        using var stream = new MemoryStream(bytes);

        var result = validator.Validate(fileName, bytes.Length, stream);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validator_Rejects_Spoofed_MagicBytes_And_Dangerous_Txt()
    {
        var validator = CreateValidator();

        // HTML disguised as PNG
        var htmlBytes = "<html><script>alert(1)</script></html>"u8.ToArray();
        using (var s = new MemoryStream(htmlBytes))
        {
            Assert.False(validator.Validate("fake.png", htmlBytes.Length, s).IsValid);
        }

        // PNG disguised as PDF
        var pngBytes = ValidPngHeader();
        using (var s = new MemoryStream(pngBytes))
        {
            Assert.False(validator.Validate("fake.pdf", pngBytes.Length, s).IsValid);
        }

        // PDF disguised as TXT
        var pdfBytes = "%PDF-1.7\n1 0 obj\n"u8.ToArray();
        using (var s = new MemoryStream(pdfBytes))
        {
            Assert.False(validator.Validate("fake.txt", pdfBytes.Length, s).IsValid);
        }

        // SVG markup inside .txt
        var svgText = "  <svg onload=\"alert(1)\"></svg>"u8.ToArray();
        using (var s = new MemoryStream(svgText))
        {
            Assert.False(validator.Validate("vector.txt", svgText.Length, s).IsValid);
        }

        // Invalid UTF-8 binary inside .txt
        var badUtf8 = new byte[] { 0xFF, 0xFE, 0x80, 0x81 };
        using (var s = new MemoryStream(badUtf8))
        {
            Assert.False(validator.Validate("binary.txt", badUtf8.Length, s).IsValid);
        }
    }

    [Fact]
    public void Validator_Rejects_Empty_And_Oversized_Files()
    {
        var validator = CreateValidator(maxBytes: 16);

        using (var empty = new MemoryStream())
        {
            Assert.False(validator.Validate("note.txt", 0, empty).IsValid);
        }

        var oversized = Encoding.UTF8.GetBytes(new string('x', 32));
        using (var s = new MemoryStream(oversized))
        {
            Assert.False(validator.Validate("note.txt", oversized.Length, s).IsValid);
        }
    }

    [Fact]
    public async Task PostAttachmentService_Deletes_Stored_File_When_Db_SaveChanges_Fails()
    {
        var storageOptions = Options.Create(new StorageOptions
        {
            RootPath = _tempRoot,
            MaxFileSizeBytes = 10 * 1024 * 1024
        });

        var storage = new LocalDiskFileStorage(storageOptions, new TestHostEnvironment(_tempRoot));
        var validator = new AttachmentValidator(new FileFormatInspector(), storageOptions);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=CompensatingDeleteTest;Trusted_Connection=True;")
            .AddInterceptors(new ThrowingSaveChangesInterceptor())
            .Options;

        await using var db = new AppDbContext(dbOptions);
        var service = new PostAttachmentService(
            db,
            storage,
            validator,
            TimeProvider.System,
            NullLogger<PostAttachmentService>.Instance);

        var pngBytes = ValidPngHeader();
        await using var stream = new MemoryStream(pngBytes);
        var input = new AttachmentUploadInput("diagram.png", pngBytes.Length, stream);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.CreatePostAsync(Guid.NewGuid(), Guid.NewGuid(), "Bài viết test lỗi DB", input));

        // THC-02: orphaned physical file must be removed by compensating delete.
        var remainingFiles = Directory.GetFiles(_tempRoot, "*", SearchOption.AllDirectories);
        Assert.Empty(remainingFiles);
    }

    public static TheoryData<string, byte[], string> ValidSignatureCases() => new()
    {
        { "photo.png", ValidPngHeader(), "image/png" },
        { "photo.jpg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01], "image/jpeg" },
        { "photo.webp", [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B', (byte)'P', (byte)'V', (byte)'P', (byte)'8', (byte)' '], "image/webp" },
        { "spec.pdf", "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n"u8.ToArray(), "application/pdf" },
        { "notes.txt", "Ghi chú tiếng Việt UTF-8 hợp lệ.\nDòng 2."u8.ToArray(), "text/plain; charset=utf-8" },
        { "doc.docx", CreateMinimalOoxmlZip("word/document.xml"), "application/vnd.openxmlformats-officedocument.wordprocessingml.document" },
        { "sheet.xlsx", CreateMinimalOoxmlZip("xl/workbook.xml"), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" }
    };

    private static byte[] ValidPngHeader() =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];

    private static byte[] CreateMinimalOoxmlZip(string partPath)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var contentTypes = archive.CreateEntry("[Content_Types].xml");
            using (var writer = new StreamWriter(contentTypes.Open(), Encoding.UTF8))
            {
                writer.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"></Types>");
            }

            var part = archive.CreateEntry(partPath);
            using (var writer = new StreamWriter(part.Open(), Encoding.UTF8))
            {
                writer.Write("<root/>");
            }
        }

        return ms.ToArray();
    }

    private AttachmentValidator CreateValidator(long maxBytes = 10 * 1024 * 1024) =>
        new(
            new FileFormatInspector(),
            Options.Create(new StorageOptions
            {
                RootPath = _tempRoot,
                MaxFileSizeBytes = maxBytes
            }));

    private sealed class ThrowingSaveChangesInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            throw new DbUpdateException("Simulated SQL commit failure.");
        }
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "CrmCommunity.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
