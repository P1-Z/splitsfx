using System.Diagnostics;
using System.Security.Cryptography;
using NAudio.Wave;
using SplitSfx.Audio;

namespace SplitSfx.Tests;

public sealed class CroppedAudioCacheTests : IDisposable
{
    private readonly string _temporaryDirectory = Path.Combine(
        Path.GetTempPath(), "SplitSfx.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Crop_IsCreatedOnlyOnRequest_ContainsExactRange_AndIsCached()
    {
        var sourcePath = Path.Combine(_temporaryDirectory, "Library", "source.wav");
        var cachePath = Path.Combine(_temporaryDirectory, "AppCache", "TemporaryCrops");
        TestAudio.WriteSineWave(sourcePath, 1, frequency: 317);
        var sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(sourcePath));
        var cache = new CroppedAudioCache(cachePath);

        Assert.Empty(Directory.GetFiles(cachePath));

        var firstTimer = Stopwatch.StartNew();
        string generatedPath;
        using (var first = await cache.GetOrCreateAsync(sourcePath, 0.25, 0.50))
        {
            firstTimer.Stop();
            generatedPath = first.Path;
            Assert.False(first.CacheHit);
            Assert.True(File.Exists(first.Path));
            using var cropped = new WaveFileReader(first.Path);
            Assert.Equal(48000, cropped.WaveFormat.SampleRate);
            Assert.Equal(1, cropped.WaveFormat.Channels);
            Assert.Equal(16, cropped.WaveFormat.BitsPerSample);
            Assert.InRange(cropped.TotalTime.TotalSeconds, 0.24998, 0.25002);

            using var original = new WaveFileReader(sourcePath);
            original.CurrentTime = TimeSpan.FromSeconds(0.25);
            var originalSample = ReadPcm16(original);
            var croppedSample = ReadPcm16(cropped);
            Assert.InRange(Math.Abs(originalSample - croppedSample), 0, 2);
        }

        var cachedTimer = Stopwatch.StartNew();
        using (var second = await cache.GetOrCreateAsync(sourcePath, 0.25, 0.50))
        {
            cachedTimer.Stop();
            Assert.True(second.CacheHit);
            Assert.Equal(generatedPath, second.Path);
        }

        Assert.True(firstTimer.Elapsed < TimeSpan.FromSeconds(2));
        Assert.True(cachedTimer.Elapsed < firstTimer.Elapsed);
        Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(sourcePath)));
        Assert.Single(Directory.GetFiles(cachePath, "*.wav"));
    }

    [Fact]
    public async Task LimitCleanup_DeletesOldestUnusedCrop_ButNeverActiveOrSourceFiles()
    {
        var sourcePath = Path.Combine(_temporaryDirectory, "Library", "source.wav");
        var cachePath = Path.Combine(_temporaryDirectory, "AppCache", "TemporaryCrops");
        TestAudio.WriteSineWave(sourcePath, 1);
        var cache = new CroppedAudioCache(cachePath, maximumBytes: 15_000);
        string oldestPath;
        using (var oldest = await cache.GetOrCreateAsync(sourcePath, 0, 0.10))
            oldestPath = oldest.Path;
        File.SetLastAccessTimeUtc(oldestPath, DateTime.UtcNow.AddMinutes(-5));

        using var active = await cache.GetOrCreateAsync(sourcePath, 0.20, 0.30);
        await WaitUntilAsync(() => !File.Exists(oldestPath), TimeSpan.FromSeconds(3));

        Assert.False(File.Exists(oldestPath));
        Assert.True(File.Exists(active.Path));
        Assert.True(File.Exists(sourcePath));
        Assert.True(await cache.GetUsageBytesAsync() < cache.MaximumBytes);
    }

    // Regression: every crop queues a cleanup, and so does releasing its lease, so
    // successive drags overlap constantly. Cleanup used to refuse a request that
    // arrived while another pass held the gate, and the running pass had already
    // snapshotted the directory, so the crop that broke the limit was never
    // considered by anyone and the cache stayed over budget indefinitely.
    [Fact]
    public async Task RapidCrops_HonourTheLimit_EvenWhenCleanupPassesOverlap()
    {
        var sourcePath = Path.Combine(_temporaryDirectory, "Library", "source.wav");
        var cachePath = Path.Combine(_temporaryDirectory, "AppCache", "TemporaryCrops");
        TestAudio.WriteSineWave(sourcePath, 4);
        var cache = new CroppedAudioCache(cachePath, maximumBytes: 40_000);

        // Concurrent, because sequential awaits never overlap and a request is
        // only refused while another pass holds the cleanup gate. Several bursts,
        // because whether the last request of a burst is the refused one is a
        // race: one burst caught the original defect about half the time.
        for (var burst = 0; burst < 3; burst++)
        {
            var offset = burst * 0.005;
            await Task.WhenAll(Enumerable.Range(0, 40).Select(index => Task.Run(async () =>
            {
                var start = (index * 0.1) + offset;
                using var lease = await cache.GetOrCreateAsync(sourcePath, start, start + 0.05);
                Assert.True(File.Exists(lease.Path));
            })));

            await WaitUntilAsync(
                () => cache.GetUsageBytesAsync().GetAwaiter().GetResult() < cache.MaximumBytes,
                TimeSpan.FromSeconds(10));
        }

        Assert.True(await cache.GetUsageBytesAsync() < cache.MaximumBytes);
        Assert.True(File.Exists(sourcePath));
    }

    [Fact]
    public async Task Clear_DeletesOnlyGeneratedWaves_AndSkipsAnActiveDragLease()
    {
        var sourcePath = Path.Combine(_temporaryDirectory, "Library", "source.wav");
        var cachePath = Path.Combine(_temporaryDirectory, "AppCache", "TemporaryCrops");
        var unrelatedPath = Path.Combine(cachePath, "do-not-touch.txt");
        var unrelatedWave = Path.Combine(cachePath, "unrelated.wav");
        TestAudio.WriteSineWave(sourcePath, 0.5);
        var cache = new CroppedAudioCache(cachePath);
        await File.WriteAllTextAsync(unrelatedPath, "not generated audio");
        TestAudio.WriteSineWave(unrelatedWave, 0.05);
        using var active = await cache.GetOrCreateAsync(sourcePath, 0.10, 0.20);

        var whileActive = await cache.ClearAsync();

        Assert.Equal(0, whileActive.DeletedBytes);
        Assert.Equal(1, whileActive.SkippedActiveFiles);
        Assert.True(File.Exists(active.Path));
        active.Dispose();
        var afterDrag = await cache.ClearAsync();
        Assert.True(afterDrag.DeletedBytes > 0);
        Assert.False(File.Exists(active.Path));
        Assert.True(File.Exists(unrelatedPath));
        Assert.True(File.Exists(unrelatedWave));
        Assert.True(File.Exists(sourcePath));
    }

    private static short ReadPcm16(WaveStream reader)
    {
        var bytes = new byte[2];
        Assert.Equal(2, reader.Read(bytes, 0, bytes.Length));
        return BitConverter.ToInt16(bytes);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed >= timeout)
                throw new TimeoutException("The asynchronous cache cleanup did not complete in time.");
            await Task.Delay(20);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
    }
}
