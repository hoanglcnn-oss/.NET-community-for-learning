using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;

namespace CrmCommunity.Tests;

public sealed class AudioResourceSliceTests
{
    [Fact]
    public void AudioObjectMetadata_RoundTripsTypedContract_AndRejectsUnknownFields()
    {
        var original = new AudioObjectMetadata(
            Codec: "opus",
            Channels: 1,
            SampleRate: 48000,
            WaveformPeaks: [0f, 0.25f, 1f]);

        var json = AudioObjectMetadata.Serialize(original);

        Assert.Equal(
            "{\"codec\":\"opus\",\"channels\":1,\"sampleRate\":48000,\"waveformPeaks\":[0,0.25,1]}",
            json);
        Assert.True(AudioObjectMetadata.TryParse(json, out var parsed, out var error), error);
        Assert.NotNull(parsed);
        Assert.Equal(original.Codec, parsed!.Codec);
        Assert.Equal(original.Channels, parsed.Channels);
        Assert.Equal(original.SampleRate, parsed.SampleRate);
        Assert.Equal(original.WaveformPeaks, parsed.WaveformPeaks);

        Assert.False(AudioObjectMetadata.TryParse(
            "{\"codec\":\"opus\",\"channels\":1,\"sampleRate\":48000,\"sizeBytes\":10}",
            out _,
            out var unknownError));
        Assert.Contains("invalid", unknownError!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AudioObjectMetadata_RejectsInvalidRanges()
    {
        Assert.False(AudioObjectMetadata.TryValidate(
            new AudioObjectMetadata("opus", 0, 48000),
            out var channelsError));
        Assert.Contains("channels", channelsError!, StringComparison.OrdinalIgnoreCase);

        Assert.False(AudioObjectMetadata.TryValidate(
            new AudioObjectMetadata("opus", 1, 48000, [float.NaN]),
            out var peaksError));
        Assert.Contains("waveformPeaks", peaksError!, StringComparison.OrdinalIgnoreCase);

        Assert.False(AudioObjectMetadata.TryParse(
            "{\"codec\":\"opus\",\"channels\":1,\"sampleRate\":48000,\"waveformPeaks\":[2]}",
            out _,
            out _));
    }

    [Fact]
    public void AudioCandidateDetection_RecognizesContainers_ButDoesNotClassifyText()
    {
        var inspector = new FileSignatureInspector();

        using var webm = new MemoryStream([0x1A, 0x45, 0xDF, 0xA3, 0x01]);
        Assert.Equal(ResourceObjectType.Audios, inspector.InspectAudioCandidate(webm)?.ResourceType);

        using var wav = new MemoryStream("RIFF\x24\x00\x00\x00WAVEfmt "u8.ToArray());
        Assert.Equal("audio/wav", inspector.InspectAudioCandidate(wav)?.MediaType);

        using var mp4 = new MemoryStream([0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m']);
        Assert.Equal("audio/mp4", inspector.InspectAudioCandidate(mp4)?.MediaType);

        using var videoMp4 = new MemoryStream([0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m']);
        Assert.Equal(ResourceObjectType.Videos, inspector.InspectVideoAudioCandidate(videoMp4)?.ResourceType);
        using var videoMov = new MemoryStream([0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'q', (byte)'t', (byte)' ', (byte)' ']);
        Assert.Equal("video/quicktime", inspector.InspectVideoAudioCandidate(videoMov)?.MediaType);
        using var videoWebm = new MemoryStream([0x1A, 0x45, 0xDF, 0xA3, 0x01]);
        Assert.Equal(ResourceObjectType.Videos, inspector.InspectVideoAudioCandidate(videoWebm)?.ResourceType);
        using var text = new MemoryStream("not audio"u8.ToArray());
        Assert.Null(inspector.InspectAudioCandidate(text));
        Assert.Null(inspector.InspectVideoAudioCandidate(text));
    }

    [Fact]
    public void AudioObjectKey_UsesAudiosSegmentAndCanonicalName()
    {
        var guard = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true);
        var builder = new ObjectKeyBuilder(guard);
        var resourceId = Guid.NewGuid().ToString("N");

        var key = builder.BuildKey("mxh", "LAB00001", ResourceObjectType.Audios, resourceId, "audio.webm");

        Assert.Equal($"poc_lab/mxh/LAB00001/audios/{resourceId}/audio.webm", key);
    }

    [Theory]
    [InlineData("bytes=0-99", ByteRangeResolution.Partial, 0, 99)]
    [InlineData("bytes=100-", ByteRangeResolution.Partial, 100, 999)]
    [InlineData("bytes=-100", ByteRangeResolution.Partial, 900, 999)]
    [InlineData("bytes=1000-", ByteRangeResolution.Unsatisfiable, 0, 0)]
    public void AudioDeliveryRangeContract_IsCorrectAndNeverFakes206(
        string range,
        ByteRangeResolution expected,
        long expectedStart,
        long expectedEnd)
    {
        var parsed = HttpByteRangeParser.Parse(range, null, 1000);

        Assert.Equal(expected, parsed.Kind);
        Assert.Equal(expectedStart, parsed.Start);
        Assert.Equal(expectedEnd, parsed.End);
        Assert.Equal(expected == ByteRangeResolution.Partial ? expectedEnd - expectedStart + 1 : 1000, parsed.ContentLength);
    }
}
