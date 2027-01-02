using System.Security.Cryptography;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Security;

public enum UploadIngestStatus
{
    Accepted,
    RejectedEmpty,
    RejectedTooLarge,
    RejectedUnsupportedType,
    RejectedMalwareDetected,
    RejectedScannerUnavailable
}

public sealed record UploadIngestResult(
    UploadIngestStatus Status,
    string UploadId,
    string? SourcePath,
    long SizeBytes,
    string? SourceSha256,
    DetectedFileType? DetectedType,
    string? Detail = null);

public sealed class UploadIngestService
{
    private readonly LocalWorkspaceManager _workspace;
    private readonly FileSignatureInspector _signatureInspector;
    private readonly IMalwareScanner _malwareScanner;
    private readonly WorkspaceOptions _options;

    public UploadIngestService(
        LocalWorkspaceManager workspace,
        FileSignatureInspector signatureInspector,
        IMalwareScanner malwareScanner,
        IOptions<WorkspaceOptions> options)
    {
        _workspace = workspace;
        _signatureInspector = signatureInspector;
        _malwareScanner = malwareScanner;
        _options = options.Value;
    }

    public async Task<UploadIngestResult> IngestAsync(
        Stream content,
        CancellationToken ct = default,
        ResourceObjectType? expectedType = null,
        long? maxInputSizeBytes = null,
        bool videoToAudioExtraction = false)
    {
        // 1. Stage input, áp giới hạn kích thước input và tính SHA-256
        var uploadId = Guid.NewGuid().ToString("N");
        var sourcePath = _workspace.GetUploadSourcePath(uploadId);

        long totalBytes = 0;
        string sha256Hex;

        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(
                sourcePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                // Dùng lại một buffer 80 KiB cho mỗi lần đọc. Cách này chỉ chặn allocation
                // theo từng lần đọc, không có nghĩa toàn bộ request chỉ dùng 80 KiB RAM:
                // dữ liệu được ghi xuống local workspace và băm incremental trong cùng vòng lặp.
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    totalBytes += read;
                    // Kiểm tra giới hạn dựa trên số byte thực đọc, không dựa vào độ dài khai báo.
                    // Vượt giới hạn thì dừng ngay và xóa phần file đã stage.
                    if (totalBytes > (maxInputSizeBytes ?? _options.MaxUploadSizeBytes))
                    {
                        await fs.DisposeAsync();
                        _workspace.CleanupUpload(uploadId);
                        return new UploadIngestResult(
                            UploadIngestStatus.RejectedTooLarge,
                            uploadId,
                            null,
                            totalBytes,
                            null,
                            null,
                            $"Payload exceeded the configured input limit ({maxInputSizeBytes ?? _options.MaxUploadSizeBytes}).");
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha256.AppendData(buffer, 0, read);
                }
            }

            if (totalBytes == 0)
            {
                _workspace.CleanupUpload(uploadId);
                return new UploadIngestResult(
                    UploadIngestStatus.RejectedEmpty,
                    uploadId,
                    null,
                    0,
                    null,
                    null,
                    "Empty file is not allowed.");
            }

            sha256Hex = Convert.ToHexStringLower(sha256.GetHashAndReset());
        }
        catch
        {
            // Staging có thể lỗi giữa chừng; dọn phần upload còn dở trước khi ném lỗi ra ngoài.
            _workspace.CleanupUpload(uploadId);
            throw;
        }

        // 2. Nhận diện loại file từ nội dung
        // Phương pháp inspection được chọn theo input type/mode; mọi inspector đều dựa vào
        // nội dung file, không tin extension hay Content-Type do client gửi lên.
        var detected = videoToAudioExtraction
            ? _signatureInspector.InspectVideoAudioCandidate(sourcePath)
            : expectedType == ResourceObjectType.Audios
                ? _signatureInspector.InspectAudioCandidate(sourcePath)
                : _signatureInspector.InspectFile(sourcePath);
        if (detected is null)
        {
            _workspace.CleanupUpload(uploadId);
            return new UploadIngestResult(
                UploadIngestStatus.RejectedUnsupportedType,
                uploadId,
                null,
                totalBytes,
                sha256Hex,
                null,
                "Unsupported or unrecognized file signature.");
        }

        // 3. Áp dụng giới hạn dung lượng theo loại file
        // Stage 1 đã áp giới hạn input chung trong lúc streaming khi chưa biết loại file;
        // đến đây mới áp giới hạn riêng theo detected resource type.
        var maxForType = detected.ResourceType switch
        {
            ResourceObjectType.Images => _options.MaxImageSizeBytes,
            ResourceObjectType.Documents => _options.MaxDocumentSizeBytes,
            ResourceObjectType.Videos => _options.MaxVideoSizeBytes,
            ResourceObjectType.Audios => _options.MaxAudioSizeBytes,
            _ => _options.MaxUploadSizeBytes
        };

        if (totalBytes > maxForType)
        {
            _workspace.CleanupUpload(uploadId);
            return new UploadIngestResult(
                UploadIngestStatus.RejectedTooLarge,
                uploadId,
                null,
                totalBytes,
                sha256Hex,
                detected,
                $"Payload size {totalBytes} exceeded limit {maxForType} for {detected.ResourceType}.");
        }

        // 4. Quét malware và áp dụng policy fail-closed
        MalwareScanResult scanResult;
        try
        {
            scanResult = await _malwareScanner.ScanFileAsync(sourcePath, ct);
        }
        catch (Exception ex)
        {
            // Lỗi scanner được quy về Unavailable để nhánh fail-closed bên dưới reject upload.
            scanResult = new MalwareScanResult(MalwareScanVerdict.Unavailable, Detail: ex.Message);
        }

        if (scanResult.Verdict == MalwareScanVerdict.Infected)
        {
            // File Infected bị reject và đưa vào quarantine thay vì xóa tại chỗ.
            var quarantinePath = _workspace.MoveToQuarantine(uploadId);
            return new UploadIngestResult(
                UploadIngestStatus.RejectedMalwareDetected,
                uploadId,
                null,
                totalBytes,
                sha256Hex,
                detected,
                $"Malware detected ({scanResult.SignatureName ?? "unknown"}); quarantined at '{quarantinePath}'.");
        }

        if (scanResult.Verdict != MalwareScanVerdict.Clean)
        {
            // Fail-closed: chỉ verdict Clean rõ ràng mới được đi tiếp; Unavailable hoặc mọi
            // verdict không xác nhận được Clean đều reject và cleanup dữ liệu đã stage.
            _workspace.CleanupUpload(uploadId);
            return new UploadIngestResult(
                UploadIngestStatus.RejectedScannerUnavailable,
                uploadId,
                null,
                totalBytes,
                sha256Hex,
                detected,
                scanResult.Detail ?? "Malware scanner unavailable (fail-closed).");
        }

        // 5. Trả kết quả ingestion đã chấp nhận
        // UploadIngestResult là contract giữa shared ingestion và resource-specific pipeline:
        // nó cung cấp source đã stage, kích thước, SHA-256 và loại file đã nhận diện.
        // Accepted chỉ có nghĩa file đã vượt qua các ingestion check; Resource chưa Ready
        // và chưa có object nào được publish lên Object Storage. Verdict Clean chỉ là kết quả
        // của một lớp kiểm tra, không phải bảo đảm tuyệt đối file không chứa malware.
        return new UploadIngestResult(
            UploadIngestStatus.Accepted,
            uploadId,
            sourcePath,
            totalBytes,
            sha256Hex,
            detected);
    }
}
