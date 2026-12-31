namespace CrmCommunity.Web.Data.ResourceLab.Entities;

// Kết quả transcription thuộc Resource (không thuộc Attachment).
// Một Resource có thể có nhiều kết quả cho các transcription identity khác nhau
// (TranscriptionProfileId + TranscriptionProfileVersion); nhiều Attachment của cùng
// Resource dùng chung một kết quả.
public sealed class AudioTranscription
{
    public Guid Id { get; set; }
    public Guid ResourceId { get; set; }
    public string TranscriptionProfileId { get; set; } = string.Empty;
    public string TranscriptionProfileVersion { get; set; } = string.Empty;
    public string TranscriptText { get; set; } = string.Empty;

    // Timestamped segments được lưu dạng JSON (nvarchar(max)) ở phiên bản đầu tiên.
    public string SegmentsJson { get; set; } = "[]";

    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public Resource Resource { get; set; } = null!;
}
