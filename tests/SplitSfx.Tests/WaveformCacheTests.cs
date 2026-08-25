using SplitSfx.Audio;

namespace SplitSfx.Tests;

public sealed class WaveformCacheTests : IDisposable
{
    private readonly string _temporaryDirectory = Path.Combine(Path.GetTempPath(), "SplitSfx.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Cache_GeneratesRealPeaks_AndReloadsCompactEntry()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var source = Path.Combine(_temporaryDirectory, "tone.wav");
        TestAudio.WriteSineWave(source, 0.5, frequency: 1000);
        var info = new FileInfo(source);
        var cache = new WaveformCache(Path.Combine(_temporaryDirectory, "cache"), 512);

        var first = await cache.GetOrCreateAsync(source, info.Length, info.LastWriteTimeUtc.Ticks);
        var second = await cache.GetOrCreateAsync(source, info.Length, info.LastWriteTimeUtc.Ticks);

        Assert.Equal(first.Key, second.Key);
        Assert.Equal(512, first.Data.PeakCount);
        Assert.InRange(first.Data.DurationSeconds, 0.49, 0.51);
        Assert.Contains(first.Data.Maximums, value => value > short.MaxValue * 0.7);
        Assert.Contains(first.Data.Minimums, value => value < short.MinValue * 0.7);
        var cacheFile = Assert.Single(Directory.GetFiles(Path.Combine(_temporaryDirectory, "cache"), "*.pks"));
        Assert.InRange(new FileInfo(cacheFile).Length, 2000, 2200);
    }

    [Fact]
    public async Task Clear_RemovesManagedWaveformEntries_WithoutTouchingSourceAudio()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var sourcePath = Path.Combine(_temporaryDirectory, "source.wav");
        var cachePath = Path.Combine(_temporaryDirectory, "cache");
        TestAudio.WriteSineWave(sourcePath, 0.1);
        var info = new FileInfo(sourcePath);
        var cache = new WaveformCache(cachePath, 256);
        await cache.GetOrCreateAsync(sourcePath, info.Length, info.LastWriteTimeUtc.Ticks);
        Assert.NotEmpty(Directory.GetFiles(cachePath));

        await cache.ClearAsync();

        Assert.Empty(Directory.GetFiles(cachePath));
        Assert.True(File.Exists(sourcePath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
    }
}
