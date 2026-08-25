using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NAudio.Wave;

namespace SplitSfx.Audio;

/// <summary>
/// Lazily materializes waveform selections as ordinary WAV files for native
/// file drag/drop. The cache owns only top-level .wav files under its dedicated
/// directory and never receives deletion targets from callers.
/// </summary>
public sealed class CroppedAudioCache
{
    public const long DefaultMaximumBytes = 20L * 1024 * 1024 * 1024;

    private readonly string _directory;
    private readonly string _directoryPrefix;
    private readonly long _maximumBytes;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _generationLocks =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);
    private int _cleanupRequested;
    private readonly object _activeGate = new();
    private readonly Dictionary<string, int> _activeFiles = new(StringComparer.OrdinalIgnoreCase);

    public CroppedAudioCache(string directory, long maximumBytes = DefaultMaximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (maximumBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        _directory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _directoryPrefix = _directory + Path.DirectorySeparatorChar;
        _maximumBytes = maximumBytes;
        Directory.CreateDirectory(_directory);
    }

    public string DirectoryPath => _directory;
    public long MaximumBytes => _maximumBytes;

    public async Task<CroppedAudioLease> GetOrCreateAsync(
        string sourcePath,
        double selectionStartSeconds,
        double selectionEndSeconds,
        CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(sourcePath);
        var info = new FileInfo(source);
        if (!info.Exists)
            throw new FileNotFoundException("The crop source is unavailable.", source);
        if (!double.IsFinite(selectionStartSeconds)
            || !double.IsFinite(selectionEndSeconds)
            || selectionStartSeconds < 0
            || selectionEndSeconds <= selectionStartSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(selectionEndSeconds), "The selected audio range is empty or invalid.");
        }

        var startTicks = checked((long)Math.Round(selectionStartSeconds * TimeSpan.TicksPerSecond));
        var endTicks = checked((long)Math.Round(selectionEndSeconds * TimeSpan.TicksPerSecond));
        var key = CreateKey(source, info.Length, info.LastWriteTimeUtc.Ticks, startTicks, endTicks);
        var outputPath = GetOutputPath(source, key);
        var generationLock = _generationLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await generationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsValidCachedWave(outputPath, selectionEndSeconds - selectionStartSeconds))
            {
                Touch(outputPath);
                return Acquire(outputPath, cacheHit: true, TimeSpan.Zero);
            }

            DeleteManagedFile(outputPath);
            var stopwatch = Stopwatch.StartNew();
            await Task.Run(
                () => GenerateWave(
                    source, outputPath, selectionStartSeconds, selectionEndSeconds, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            var lease = Acquire(outputPath, cacheHit: false, stopwatch.Elapsed);
            QueueCleanup();
            return lease;
        }
        finally
        {
            generationLock.Release();
        }
    }

    public Task<long> GetUsageBytesAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        long total = 0;
        foreach (var file in EnumerateManagedFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { total = checked(total + file.Length); }
            catch (FileNotFoundException) { }
        }
        return total;
    }, cancellationToken);

    public async Task<TempCacheClearResult> ClearAsync(CancellationToken cancellationToken = default)
    {
        await _cleanupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        TempCacheClearResult result;
        try
        {
            result = await Task.Run(() =>
            {
                long deleted = 0;
                var skippedActive = 0;
                foreach (var file in EnumerateManagedFiles())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsActiveArtifact(file.FullName))
                    {
                        skippedActive++;
                        continue;
                    }
                    try
                    {
                        var length = file.Length;
                        DeleteManagedFile(file.FullName);
                        if (!File.Exists(file.FullName))
                            deleted += length;
                    }
                    catch (FileNotFoundException) { }
                }
                return new TempCacheClearResult(deleted, skippedActive);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _cleanupGate.Release();
        }

        // A trim requested while this clear held the gate was refused; re-arm it,
        // otherwise a crop written during the clear escapes the limit entirely.
        if (Volatile.Read(ref _cleanupRequested) == 1)
            QueueCleanup();

        return result;
    }

    private void GenerateWave(
        string sourcePath,
        string outputPath,
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = AudioReaderFactory.Open(sourcePath);
        var source = AudioReaderFactory.AsSampleProvider(reader);
        var sampleRate = source.WaveFormat.SampleRate;
        var channels = source.WaveFormat.Channels;
        if (sampleRate <= 0 || channels <= 0)
            throw new InvalidDataException("The source has an invalid audio format.");

        var startFrame = Math.Max(0, checked((long)Math.Round(startSeconds * sampleRate)));
        var endFrame = Math.Max(startFrame + 1, checked((long)Math.Round(endSeconds * sampleRate)));
        var decoderDuration = reader.TotalTime.TotalSeconds;
        if (double.IsFinite(decoderDuration) && decoderDuration > 0)
        {
            var totalFrames = checked((long)Math.Round(decoderDuration * sampleRate));
            startFrame = Math.Min(startFrame, totalFrames);
            endFrame = Math.Min(endFrame, totalFrames);
        }
        if (endFrame <= startFrame)
            throw new InvalidDataException("The selected audio range is outside the source.");

        reader.CurrentTime = TimeSpan.FromSeconds(startFrame / (double)sampleRate);
        var remainingSamples = checked((endFrame - startFrame) * channels);
        var temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var outputFormat = new WaveFormat(sampleRate, 16, channels);
            using (var writer = new WaveFileWriter(temporaryPath, outputFormat))
            {
                var buffer = new float[Math.Min(64 * 1024, Math.Max(4096, channels * 8192))];
                while (remainingSamples > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var requested = (int)Math.Min(buffer.Length, remainingSamples);
                    var read = source.Read(buffer, 0, requested);
                    if (read <= 0)
                        break;
                    writer.WriteSamples(buffer, 0, read);
                    remainingSamples -= read;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!IsValidWave(temporaryPath, (endFrame - startFrame) / (double)sampleRate, requireManagedName: false))
                throw new InvalidDataException("The decoder did not produce the complete selected range.");
            File.Move(temporaryPath, outputPath, overwrite: true);
            Touch(outputPath);
        }
        finally
        {
            try
            {
                if (IsInsideCacheDirectory(temporaryPath) && File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch (IOException) { }
        }
    }

    private bool IsValidCachedWave(string path, double expectedDurationSeconds)
    {
        return IsValidWave(path, expectedDurationSeconds, requireManagedName: true);
    }

    private bool IsValidWave(string path, double expectedDurationSeconds, bool requireManagedName)
    {
        if ((requireManagedName && !IsManagedPath(path))
            || (!requireManagedName && !IsInsideCacheDirectory(path))
            || !File.Exists(path))
            return false;
        try
        {
            using var reader = new WaveFileReader(path);
            if (reader.Length <= 0 || reader.WaveFormat.SampleRate <= 0 || reader.WaveFormat.Channels <= 0)
                return false;
            var tolerance = Math.Max(0.002, 2d / reader.WaveFormat.SampleRate);
            return Math.Abs(reader.TotalTime.TotalSeconds - expectedDurationSeconds) <= tolerance;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        {
            return false;
        }
    }

    private CroppedAudioLease Acquire(string path, bool cacheHit, TimeSpan generationTime)
    {
        lock (_activeGate)
            _activeFiles[path] = _activeFiles.GetValueOrDefault(path) + 1;
        return new CroppedAudioLease(path, cacheHit, generationTime, Release);
    }

    private void Release(string path)
    {
        lock (_activeGate)
        {
            if (!_activeFiles.TryGetValue(path, out var count))
                return;
            if (count <= 1)
                _activeFiles.Remove(path);
            else
                _activeFiles[path] = count - 1;
        }
        QueueCleanup();
    }

    private bool IsActive(string path)
    {
        lock (_activeGate)
            return _activeFiles.ContainsKey(path);
    }

    private void QueueCleanup() => _ = Task.Run(async () =>
    {
        try { await TrimToLimitAsync().ConfigureAwait(false); }
        catch { /* Cache cleanup must never affect drag or playback. */ }
    });

    /// <summary>
    /// Requests a trim, coalescing with any pass already running. A request that
    /// arrives mid-pass must not be dropped: the running pass took its directory
    /// snapshot before the newly written crop existed, so it cannot account for
    /// the very file that pushed the cache over the limit. Recording the request
    /// makes the running pass repeat instead, which keeps the 20 GB limit honest
    /// no matter how closely successive drags overlap.
    /// </summary>
    private async Task TrimToLimitAsync()
    {
        Volatile.Write(ref _cleanupRequested, 1);
        if (!await _cleanupGate.WaitAsync(0).ConfigureAwait(false))
            return;
        try
        {
            while (Interlocked.Exchange(ref _cleanupRequested, 0) == 1)
                TrimOnce();
        }
        finally
        {
            _cleanupGate.Release();
        }

        // A request can still land between the final check above and the release
        // on the line before this one. That one is ours to re-arm.
        if (Volatile.Read(ref _cleanupRequested) == 1)
            QueueCleanup();
    }

    private void TrimOnce()
    {
        var files = EnumerateManagedFiles()
            .OrderBy(file => file.LastAccessTimeUtc)
            .ThenBy(file => file.LastWriteTimeUtc)
            .ToList();
        var usage = files.Sum(file =>
        {
            try { return file.Length; }
            catch (FileNotFoundException) { return 0; }
        });
        foreach (var file in files)
        {
            if (usage < _maximumBytes)
                break;
            if (IsActiveArtifact(file.FullName))
                continue;
            try
            {
                var length = file.Length;
                DeleteManagedFile(file.FullName);
                if (!File.Exists(file.FullName))
                    usage -= length;
            }
            catch (FileNotFoundException) { }
        }
    }

    private IEnumerable<FileInfo> EnumerateManagedFiles()
    {
        if (!Directory.Exists(_directory))
            yield break;
        foreach (var path in Directory.EnumerateFiles(_directory, "*", SearchOption.TopDirectoryOnly))
        {
            if (IsManagedPath(path))
                yield return new FileInfo(path);
        }
    }

    private void DeleteManagedFile(string path)
    {
        if (!IsManagedPath(path))
            throw new InvalidOperationException("Refusing to delete a file outside the SPLITSFX crop cache.");
        try { File.Delete(path); }
        catch (FileNotFoundException) { }
    }

    private bool IsManagedPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!IsInsideCacheDirectory(fullPath))
            return false;
        var extension = Path.GetExtension(fullPath);
        if (!string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(extension, ".sfk", StringComparison.OrdinalIgnoreCase))
            return false;
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        var separator = stem.LastIndexOf('-');
        var suffix = separator < 0 ? string.Empty : stem[(separator + 1)..];
        return suffix.Length == 20 && suffix.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');
    }

    private bool IsActiveArtifact(string path)
    {
        var wavePath = string.Equals(Path.GetExtension(path), ".sfk", StringComparison.OrdinalIgnoreCase)
            ? Path.ChangeExtension(path, ".wav")
            : path;
        return IsActive(wavePath);
    }

    private bool IsInsideCacheDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(_directoryPrefix, StringComparison.OrdinalIgnoreCase)
               && string.Equals(Path.GetDirectoryName(fullPath), _directory, StringComparison.OrdinalIgnoreCase);
    }

    private string GetOutputPath(string sourcePath, string key)
    {
        var name = SanitizeName(Path.GetFileNameWithoutExtension(sourcePath));
        return Path.Combine(_directory, $"{name}-{key[..20]}.wav");
    }

    private static string CreateKey(string path, long size, long modifiedTicks, long startTicks, long endTicks)
    {
        var identity = string.Create(CultureInfo.InvariantCulture,
            $"{path.ToUpperInvariant()}|{size}|{modifiedTicks}|{startTicks}|{endTicks}|PCM16V1");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var cleaned = new string(name.Where(character => !invalid.Contains(character)).Take(48).ToArray()).Trim();
        return cleaned.Length == 0 ? "splitsfx-clip" : cleaned;
    }

    private static void Touch(string path)
    {
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}

public sealed class CroppedAudioLease : IDisposable
{
    private Action<string>? _release;

    internal CroppedAudioLease(string path, bool cacheHit, TimeSpan generationTime, Action<string> release)
    {
        Path = path;
        CacheHit = cacheHit;
        GenerationTime = generationTime;
        _release = release;
    }

    public string Path { get; }
    public bool CacheHit { get; }
    public TimeSpan GenerationTime { get; }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke(Path);
}

public sealed record TempCacheClearResult(long DeletedBytes, int SkippedActiveFiles);
