using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using NAudio.Wave;

namespace SplitSfx.Audio;

public sealed class WaveformCache
{
    public const int DefaultPeakCount = 4096;
    // Version 2 records waveforms for decoders that cannot report TotalTime
    // (notably some FLAC streams) using the duration already read by TagLib.
    private const int FormatVersion = 2;
    private readonly string _cacheDirectory;
    private readonly int _peakCount;

    public WaveformCache(string cacheDirectory, int peakCount = DefaultPeakCount)
    {
        _cacheDirectory = cacheDirectory;
        _peakCount = Math.Clamp(peakCount, 256, 16384);
        Directory.CreateDirectory(cacheDirectory);
    }

    public string GetCacheKey(string sourcePath, long sizeBytes, long lastWriteUtcTicks)
    {
        var identity = $"{Path.GetFullPath(sourcePath).ToUpperInvariant()}|{sizeBytes}|{lastWriteUtcTicks}|{_peakCount}|{FormatVersion}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    public Task ClearAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (!Directory.Exists(_cacheDirectory))
            return;

        foreach (var path in Directory.EnumerateFiles(_cacheDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Delete(path);
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }, cancellationToken);

    public async Task<(string Key, WaveformData Data)> GetOrCreateAsync(
        string sourcePath,
        long sizeBytes,
        long lastWriteUtcTicks,
        CancellationToken cancellationToken = default,
        double knownDurationSeconds = 0)
    {
        var key = GetCacheKey(sourcePath, sizeBytes, lastWriteUtcTicks);
        var cachePath = Path.Combine(_cacheDirectory, key + ".pks");
        if (File.Exists(cachePath))
        {
            try
            {
                return (key, await LoadAsync(cachePath, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or EndOfStreamException)
            {
                // A partial or old cache entry is regenerated below.
            }
        }

        var waveform = await Task.Run(
            () => Generate(sourcePath, knownDurationSeconds, cancellationToken), cancellationToken).ConfigureAwait(false);
        await SaveAtomicallyAsync(cachePath, waveform, cancellationToken).ConfigureAwait(false);
        return (key, waveform);
    }

    private WaveformData Generate(
        string sourcePath,
        double knownDurationSeconds,
        CancellationToken cancellationToken)
    {
        using var reader = AudioReaderFactory.Open(sourcePath);
        var provider = AudioReaderFactory.AsSampleProvider(reader);
        var format = provider.WaveFormat;
        var channels = Math.Max(1, format.Channels);
        var sampleRate = Math.Max(1, format.SampleRate);
        var decoderDuration = reader.TotalTime.TotalSeconds;
        var duration = double.IsFinite(decoderDuration) && decoderDuration > 0
            ? decoderDuration
            : double.IsFinite(knownDurationSeconds) && knownDurationSeconds > 0
                ? knownDurationSeconds
                : 0.000001;
        var totalFrames = Math.Max(1L, (long)Math.Ceiling(duration * sampleRate));
        var minimums = Enumerable.Repeat(float.PositiveInfinity, _peakCount).ToArray();
        var maximums = Enumerable.Repeat(float.NegativeInfinity, _peakCount).ToArray();
        var buffer = ArrayPool<float>.Shared.Rent(8192 * channels);
        long frameIndex = 0;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = provider.Read(buffer, 0, buffer.Length - buffer.Length % channels);
                if (read <= 0)
                    break;
                var frames = read / channels;
                for (var frame = 0; frame < frames; frame++, frameIndex++)
                {
                    var minimum = 1f;
                    var maximum = -1f;
                    var baseIndex = frame * channels;
                    for (var channel = 0; channel < channels; channel++)
                    {
                        var sample = Math.Clamp(buffer[baseIndex + channel], -1f, 1f);
                        minimum = Math.Min(minimum, sample);
                        maximum = Math.Max(maximum, sample);
                    }
                    var peakIndex = (int)Math.Min(_peakCount - 1, frameIndex * _peakCount / totalFrames);
                    minimums[peakIndex] = Math.Min(minimums[peakIndex], minimum);
                    maximums[peakIndex] = Math.Max(maximums[peakIndex], maximum);
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }

        var minimumShorts = new short[_peakCount];
        var maximumShorts = new short[_peakCount];
        for (var index = 0; index < _peakCount; index++)
        {
            var minimum = float.IsFinite(minimums[index]) ? minimums[index] : 0;
            var maximum = float.IsFinite(maximums[index]) ? maximums[index] : 0;
            minimumShorts[index] = (short)Math.Round(minimum * short.MaxValue);
            maximumShorts[index] = (short)Math.Round(maximum * short.MaxValue);
        }

        var actualDuration = frameIndex / (double)sampleRate;
        return new WaveformData(actualDuration > 0 ? actualDuration : duration, sampleRate, channels, minimumShorts, maximumShorts);
    }

    private static async Task<WaveformData> LoadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (new string(reader.ReadChars(4)) != "P1ZP")
            throw new InvalidDataException("Invalid waveform cache signature.");
        if (reader.ReadInt32() != FormatVersion)
            throw new InvalidDataException("Unsupported waveform cache version.");
        var duration = reader.ReadDouble();
        var sampleRate = reader.ReadInt32();
        var channels = reader.ReadInt32();
        var count = reader.ReadInt32();
        if (count is < 1 or > 16384)
            throw new InvalidDataException("Invalid waveform peak count.");
        var minimums = new short[count];
        var maximums = new short[count];
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            minimums[index] = reader.ReadInt16();
            maximums[index] = reader.ReadInt16();
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return new WaveformData(duration, sampleRate, channels, minimums, maximums);
    }

    private static async Task SaveAtomicallyAsync(string path, WaveformData data, CancellationToken cancellationToken)
    {
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.Asynchronous))
            {
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write("P1ZP".ToCharArray());
                writer.Write(FormatVersion);
                writer.Write(data.DurationSeconds);
                writer.Write(data.SampleRate);
                writer.Write(data.Channels);
                writer.Write(data.PeakCount);
                for (var index = 0; index < data.PeakCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.Write(data.Minimums[index]);
                    writer.Write(data.Maximums[index]);
                }
                writer.Flush();
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}
