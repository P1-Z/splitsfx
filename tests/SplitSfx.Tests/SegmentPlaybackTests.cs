using SplitSfx.Audio;

namespace SplitSfx.Tests;

public sealed class SegmentPlaybackTests : IDisposable
{
    private readonly string _temporaryDirectory = Path.Combine(Path.GetTempPath(), "SplitSfx.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void SampleLimit_StopsAtExactRequestedSelectionFrame()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var sourcePath = Path.Combine(_temporaryDirectory, "source.wav");
        TestAudio.WriteSineWave(sourcePath, 1, 48000, 440);
        using var reader = AudioReaderFactory.Open(sourcePath);
        reader.CurrentTime = TimeSpan.FromSeconds(0.325);
        var source = AudioReaderFactory.AsSampleProvider(reader);
        const int selectionFrames = 7440;
        var segment = new SampleLimitProvider(source, selectionFrames * source.WaveFormat.Channels);
        var buffer = new float[997];
        var samplesRead = 0;
        int read;
        while ((read = segment.Read(buffer, 0, buffer.Length)) > 0)
            samplesRead += read;

        Assert.Equal(selectionFrames * source.WaveFormat.Channels, samplesRead);
        Assert.Equal(0, segment.Read(buffer, 0, buffer.Length));
    }

    public void Dispose()
    {
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
    }
}
