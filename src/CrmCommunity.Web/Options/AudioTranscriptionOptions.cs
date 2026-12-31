namespace CrmCommunity.Web.Options;

// Cấu hình danh tính transcription (TranscriptionProfileId + ProfileVersion).
// Profile mặc định dự kiến dùng model Whisper Small multilingual, nhưng đường dẫn
// model không được hardcode ở đây; worker inference (slice sau) tự cấu hình đường dẫn.
public sealed class AudioTranscriptionOptions
{
    public const string SectionName = "AudioTranscription";
    public const string DefaultProfileId = "audio-whisper-small";
    public const string DefaultProfileVersion = "1";

    public string ProfileId { get; set; } = DefaultProfileId;
    public string ProfileVersion { get; set; } = DefaultProfileVersion;
}
