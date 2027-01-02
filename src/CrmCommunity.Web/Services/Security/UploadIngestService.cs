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
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    totalBytes += read;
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
            _workspace.CleanupUpload(uploadId);
            throw;
        }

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

        MalwareScanResult scanResult;
        try
        {
            scanResult = await _malwareScanner.ScanFileAsync(sourcePath, ct);
        }
        catch (Exception ex)
        {
            scanResult = new MalwareScanResult(MalwareScanVerdict.Unavailable, Detail: ex.Message);
        }

        if (scanResult.Verdict == MalwareScanVerdict.Infected)
        {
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

        return new UploadIngestResult(
            UploadIngestStatus.Accepted,
            uploadId,
            sourcePath,
            totalBytes,
            sha256Hex,
            detected);
    }
}
