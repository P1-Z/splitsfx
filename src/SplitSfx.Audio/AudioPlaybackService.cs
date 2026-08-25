using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SplitSfx.Audio;

public enum AudioPlaybackState
{
    Stopped,
    Loading,
    Playing,
    Paused
}

public sealed class AudioPlaybackService : IDisposable
{
    public const int OutputSampleRate = 48000;
    public const int OutputChannels = 2;
    private const int PrefetchFrames = 2048;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private readonly System.Threading.Timer _positionTimer;
    private readonly Func<IWavePlayer> _outputFactory;
    private readonly Func<string, WaveStream> _readerFactory;
    private readonly SwitchingSampleProvider _switcher;
    private IWavePlayer? _output;
    private PlaybackSession? _session;
    private long _sessionId;
    private AudioPlaybackState _state;
    private bool _disposed;

    public AudioPlaybackService(
        Func<IWavePlayer>? outputFactory = null,
        Func<string, WaveStream>? readerFactory = null)
    {
        _outputFactory = outputFactory ?? (() => new WasapiOut(AudioClientShareMode.Shared, true, 10));
        _readerFactory = readerFactory ?? AudioReaderFactory.Open;
        _switcher = new SwitchingSampleProvider(
            WaveFormat.CreateIeeeFloatWaveFormat(OutputSampleRate, OutputChannels),
            HandleProviderEnded);
        _positionTimer = new System.Threading.Timer(ReportPosition, null, Timeout.Infinite, Timeout.Infinite);
    }

    public event EventHandler<PlaybackPositionEventArgs>? PositionChanged;
    public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded;
    public event EventHandler<PlaybackStartedEventArgs>? PlaybackStarted;

    public AudioPlaybackState State
    {
        get
        {
            lock (_gate)
                return _state;
        }
    }

    public async Task WarmUpAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _engineGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_output is not null)
                    return;
            }

            IWavePlayer? output = null;
            try
            {
                output = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var created = _outputFactory();
                    created.Init(_switcher.ToWaveProvider());
                    created.PlaybackStopped += (_, args) => HandleOutputStopped(created, args.Exception);
                    // Keep the device clock running and feed silence whenever
                    // there is no source. Starting/stopping the hardware stream
                    // per click is both slow and prone to dropping short clips.
                    created.Play();
                    return created;
                }, cancellationToken).ConfigureAwait(false);

                lock (_gate)
                {
                    if (_disposed)
                        return;
                    _output = output;
                    output = null;
                }
            }
            finally
            {
                output?.Dispose();
            }
        }
        finally
        {
            _engineGate.Release();
        }
    }

    public async Task<bool> PlayAsync(
        string path,
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var stopwatch = Stopwatch.StartNew();
        var sessionId = BeginLoadingSession();
        PreparedPlayback? prepared = null;
        try
        {
            var warmup = WarmUpAsync(cancellationToken);
            var preparation = Task.Run(
                () => PreparePlayback(path, startSeconds, endSeconds, cancellationToken),
                cancellationToken);
            await Task.WhenAll(warmup, preparation).ConfigureAwait(false);
            prepared = await preparation.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            lock (_gate)
            {
                if (_disposed || sessionId != _sessionId || _state != AudioPlaybackState.Loading || _output is null)
                    return false;

                var session = new PlaybackSession(
                    sessionId, path, prepared.Reader, prepared.Provider,
                    prepared.StartSeconds, prepared.EndSeconds);
                _session = session;
                _switcher.SetSource(sessionId, session.Provider);
                _state = AudioPlaybackState.Playing;
                prepared = null;
            }

            stopwatch.Stop();
            _positionTimer.Change(0, 16);
            PlaybackStarted?.Invoke(this, new PlaybackStartedEventArgs(sessionId, path, stopwatch.Elapsed));
            return true;
        }
        catch
        {
            EndLoadingSessionIfCurrent(sessionId);
            throw;
        }
        finally
        {
            prepared?.Dispose();
        }
    }

    public bool Pause()
    {
        lock (_gate)
        {
            if (_disposed || _state != AudioPlaybackState.Playing || _output is null || _session is null)
                return false;
            _switcher.SetPaused(true);
            _state = AudioPlaybackState.Paused;
        }
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        return true;
    }

    public bool Resume()
    {
        lock (_gate)
        {
            if (_disposed || _state != AudioPlaybackState.Paused || _output is null || _session is null)
                return false;
            _switcher.SetPaused(false);
            _state = AudioPlaybackState.Playing;
        }
        _positionTimer.Change(0, 16);
        return true;
    }

    public void Stop()
    {
        PlaybackSession? session;
        lock (_gate)
        {
            _sessionId++;
            _switcher.ClearSource();
            session = _session;
            _session = null;
            _state = AudioPlaybackState.Stopped;
        }

        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        session?.Dispose();
    }

    private long BeginLoadingSession()
    {
        PlaybackSession? previous;
        long sessionId;
        lock (_gate)
        {
            sessionId = ++_sessionId;
            _switcher.ClearSource();
            previous = _session;
            _session = null;
            _state = AudioPlaybackState.Loading;
        }
        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        previous?.Dispose();
        return sessionId;
    }

    private void EndLoadingSessionIfCurrent(long sessionId)
    {
        lock (_gate)
        {
            if (sessionId == _sessionId && _state == AudioPlaybackState.Loading)
                _state = AudioPlaybackState.Stopped;
        }
    }

    private PreparedPlayback PreparePlayback(
        string path,
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WaveStream? reader = null;
        try
        {
            reader = _readerFactory(path);
            var duration = reader.TotalTime.TotalSeconds;
            var hasDecoderDuration = double.IsFinite(duration) && duration > 0.00001;
            var start = hasDecoderDuration
                ? Math.Clamp(startSeconds, 0, duration)
                : Math.Max(0, startSeconds);
            var hasRequestedEnd = double.IsFinite(endSeconds)
                                  && endSeconds < TimeSpan.MaxValue.TotalSeconds;
            var end = hasDecoderDuration
                ? Math.Clamp(endSeconds, start, duration)
                : hasRequestedEnd ? Math.Max(start, endSeconds) : double.PositiveInfinity;
            if (double.IsFinite(end) && end - start <= 0.00001)
                throw new InvalidDataException("The requested preview region is empty.");

            reader.CurrentTime = TimeSpan.FromSeconds(start);
            var source = AudioReaderFactory.AsSampleProvider(reader);
            ISampleProvider provider = source;
            if (double.IsFinite(end))
            {
                var frameCount = checked((long)Math.Round(
                    (end - start) * source.WaveFormat.SampleRate,
                    MidpointRounding.AwayFromZero));
                var sampleCount = checked(frameCount * source.WaveFormat.Channels);
                provider = new SampleLimitProvider(source, sampleCount);
            }
            provider = ConvertChannels(provider, OutputChannels);
            if (provider.WaveFormat.SampleRate != OutputSampleRate)
                provider = new WdlResamplingSampleProvider(provider, OutputSampleRate);
            provider = new PrefetchedSampleProvider(
                provider, PrefetchFrames * provider.WaveFormat.Channels, cancellationToken);
            var prepared = new PreparedPlayback(reader, provider, start, end);
            reader = null;
            return prepared;
        }
        finally
        {
            reader?.Dispose();
        }
    }

    private static ISampleProvider ConvertChannels(ISampleProvider source, int targetChannels)
    {
        if (source.WaveFormat.Channels == targetChannels)
            return source;
        if (source.WaveFormat.Channels == 1 && targetChannels == 2)
            return new MonoToStereoSampleProvider(source);
        if (targetChannels == 2)
            return new StereoDownmixSampleProvider(source);
        throw new NotSupportedException($"Cannot preview {source.WaveFormat.Channels}-channel audio as {targetChannels} channels.");
    }

    private void ReportPosition(object? _)
    {
        double position;
        lock (_gate)
        {
            if (_session is null || _state != AudioPlaybackState.Playing)
                return;
            position = Math.Clamp(
                _session.Reader.CurrentTime.TotalSeconds,
                _session.StartSeconds,
                _session.EndSeconds);
        }
        PositionChanged?.Invoke(this, new PlaybackPositionEventArgs(position));
    }

    private void HandleProviderEnded(long sessionId, Exception? error) =>
        ThreadPool.QueueUserWorkItem(_ => CompleteSession(sessionId, error));

    private void CompleteSession(long sessionId, Exception? error)
    {
        PlaybackSession? session;
        lock (_gate)
        {
            if (_session is null || _session.Id != sessionId || sessionId != _sessionId)
                return;
            session = _session;
            _session = null;
            _state = AudioPlaybackState.Stopped;
        }

        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        var finalPosition = error is null
            ? double.IsFinite(session.EndSeconds)
                ? session.EndSeconds
                : session.Reader.CurrentTime.TotalSeconds
            : double.NaN;
        session.Dispose();
        if (error is null)
            PositionChanged?.Invoke(this, new PlaybackPositionEventArgs(finalPosition));
        PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(sessionId, session.SourcePath, error));
    }

    private void HandleOutputStopped(IWavePlayer completedOutput, Exception? error)
    {
        PlaybackSession? session;
        lock (_gate)
        {
            if (!ReferenceEquals(_output, completedOutput))
                return;
            _sessionId++;
            _switcher.ClearSource();
            session = _session;
            _session = null;
            _output = null;
            _state = AudioPlaybackState.Stopped;
        }

        _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        session?.Dispose();
        completedOutput.Dispose();
        if (session is not null)
        {
            PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(
                session.Id, session.SourcePath,
                error ?? new InvalidOperationException("The audio output device stopped unexpectedly.")));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Stop();
        IWavePlayer? output;
        lock (_gate)
        {
            _disposed = true;
            output = _output;
            _output = null;
        }
        if (output is not null)
        {
            try { output.Stop(); }
            catch (ObjectDisposedException) { }
            output.Dispose();
        }
        _positionTimer.Dispose();
        _engineGate.Dispose();
    }

    private sealed class PlaybackSession(
        long id,
        string sourcePath,
        WaveStream reader,
        ISampleProvider provider,
        double startSeconds,
        double endSeconds) : IDisposable
    {
        public long Id { get; } = id;
        public string SourcePath { get; } = sourcePath;
        public WaveStream Reader { get; } = reader;
        public ISampleProvider Provider { get; } = provider;
        public double StartSeconds { get; } = startSeconds;
        public double EndSeconds { get; } = endSeconds;
        public void Dispose() => Reader.Dispose();
    }

    private sealed class PreparedPlayback(
        WaveStream reader,
        ISampleProvider provider,
        double startSeconds,
        double endSeconds) : IDisposable
    {
        public WaveStream Reader { get; } = reader;
        public ISampleProvider Provider { get; } = provider;
        public double StartSeconds { get; } = startSeconds;
        public double EndSeconds { get; } = endSeconds;
        public void Dispose() => Reader.Dispose();
    }
}

public sealed class PlaybackPositionEventArgs(double positionSeconds) : EventArgs
{
    public double PositionSeconds { get; } = positionSeconds;
}

public sealed class PlaybackStartedEventArgs(long sessionId, string sourcePath, TimeSpan preparationTime) : EventArgs
{
    public long SessionId { get; } = sessionId;
    public string SourcePath { get; } = sourcePath;
    public TimeSpan PreparationTime { get; } = preparationTime;
}

public sealed class PlaybackEndedEventArgs(long sessionId, string? sourcePath, Exception? error) : EventArgs
{
    public long SessionId { get; } = sessionId;
    public string? SourcePath { get; } = sourcePath;
    public Exception? Error { get; } = error;
}

public sealed class SampleLimitProvider(ISampleProvider source, long samplesRemaining) : ISampleProvider
{
    private long _remaining = Math.Max(0, samplesRemaining);
    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        if (_remaining <= 0)
            return 0;
        var requested = (int)Math.Min(count, _remaining);
        var read = source.Read(buffer, offset, requested);
        _remaining -= read;
        return read;
    }
}

internal sealed class SwitchingSampleProvider(
    WaveFormat waveFormat,
    Action<long, Exception?> sourceEnded) : ISampleProvider
{
    private readonly object _gate = new();
    // Sixteen frames at the fixed 48 kHz output rate is 0.33 ms: long
    // enough to remove a hard sample-to-zero edge, but too short to sound
    // like a fade or a synthetic tail.
    private readonly int _transitionFrames = 16;
    private readonly float[] _lastOutput = new float[waveFormat.Channels];
    private readonly float[] _transitionStart = new float[waveFormat.Channels];
    private ISampleProvider? _source;
    private long _sourceId;
    private bool _paused;
    private int _fadeOutFramesRemaining;
    private int _fadeInFramesRemaining;
    public WaveFormat WaveFormat { get; } = waveFormat;

    public void SetSource(long sourceId, ISampleProvider source)
    {
        if (!source.WaveFormat.Equals(WaveFormat))
            throw new ArgumentException("The preview source must match the persistent output format.", nameof(source));
        lock (_gate)
        {
            _sourceId = sourceId;
            _source = source;
            _paused = false;
            BeginFadeIn();
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_paused == paused)
                return;
            _paused = paused;
            if (paused)
                BeginFadeOut();
            else
                BeginFadeIn();
        }
    }

    public void ClearSource()
    {
        lock (_gate)
        {
            _source = null;
            _paused = false;
            BeginFadeOut();
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        long endedId = 0;
        Exception? error = null;
        var read = 0;
        lock (_gate)
        {
            if (_source is not null && !_paused)
            {
                try
                {
                    read = _source.Read(buffer, offset, count);
                }
                catch (Exception exception)
                {
                    error = exception;
                }
                if (read <= 0 || error is not null)
                {
                    endedId = _sourceId;
                    _source = null;
                    read = 0;
                }
                else
                    ApplyFadeIn(buffer, offset, read);
            }

            if (read <= 0)
            {
                FillFadeOut(buffer, offset, count);
                read = count;
            }
            else
                RememberLastOutput(buffer, offset, read);
        }

        if (read < count)
            ClearSamples(buffer, offset + read, count - read);
        if (endedId != 0)
            sourceEnded(endedId, error);
        return count;
    }

    private void BeginFadeOut()
    {
        Array.Copy(_lastOutput, _transitionStart, _lastOutput.Length);
        _fadeOutFramesRemaining = _transitionFrames;
        _fadeInFramesRemaining = 0;
    }

    private void BeginFadeIn()
    {
        Array.Copy(_lastOutput, _transitionStart, _lastOutput.Length);
        _fadeInFramesRemaining = _transitionFrames;
        _fadeOutFramesRemaining = 0;
    }

    private void ApplyFadeIn(float[] buffer, int offset, int sampleCount)
    {
        if (_fadeInFramesRemaining <= 0)
            return;
        var channels = WaveFormat.Channels;
        var frames = Math.Min(sampleCount / channels, _fadeInFramesRemaining);
        var firstFrame = _transitionFrames - _fadeInFramesRemaining;
        for (var frame = 0; frame < frames; frame++)
        {
            var progress = (firstFrame + frame + 1f) / _transitionFrames;
            var blend = 0.5f - 0.5f * MathF.Cos(MathF.PI * progress);
            var frameOffset = offset + frame * channels;
            for (var channel = 0; channel < channels; channel++)
            {
                buffer[frameOffset + channel] =
                    _transitionStart[channel] * (1f - blend) + buffer[frameOffset + channel] * blend;
            }
        }
        _fadeInFramesRemaining -= frames;
    }

    private void FillFadeOut(float[] buffer, int offset, int sampleCount)
    {
        ClearSamples(buffer, offset, sampleCount);
        if (_fadeOutFramesRemaining <= 0)
        {
            Array.Clear(_lastOutput);
            return;
        }

        var channels = WaveFormat.Channels;
        var frames = Math.Min(sampleCount / channels, _fadeOutFramesRemaining);
        var firstFrame = _transitionFrames - _fadeOutFramesRemaining;
        for (var frame = 0; frame < frames; frame++)
        {
            var progress = (firstFrame + frame + 1f) / _transitionFrames;
            var remaining = 0.5f + 0.5f * MathF.Cos(MathF.PI * progress);
            var frameOffset = offset + frame * channels;
            for (var channel = 0; channel < channels; channel++)
                buffer[frameOffset + channel] = _transitionStart[channel] * remaining;
        }
        _fadeOutFramesRemaining -= frames;
        RememberLastOutput(buffer, offset, frames * channels);
        if (_fadeOutFramesRemaining <= 0)
            Array.Clear(_lastOutput);
    }

    private static void ClearSamples(float[] buffer, int offset, int sampleCount)
    {
        // SampleToWaveProvider exposes a float[] overlay over its reusable
        // byte[] output buffer. Array.Clear observes the runtime byte-array
        // type and clears only sampleCount bytes instead of floats, leaving
        // stale audio in three quarters of the WASAPI buffer.
        for (var index = 0; index < sampleCount; index++)
            buffer[offset + index] = 0f;
    }

    private void RememberLastOutput(float[] buffer, int offset, int sampleCount)
    {
        var channels = WaveFormat.Channels;
        var frames = sampleCount / channels;
        if (frames <= 0)
            return;
        var finalFrameOffset = offset + (frames - 1) * channels;
        for (var channel = 0; channel < channels; channel++)
            _lastOutput[channel] = buffer[finalFrameOffset + channel];
    }
}

internal sealed class PrefetchedSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly float[] _prefetched;
    private int _position;

    public PrefetchedSampleProvider(ISampleProvider source, int requestedSamples, CancellationToken cancellationToken)
    {
        _source = source;
        _prefetched = new float[Math.Max(1, requestedSamples)];
        cancellationToken.ThrowIfCancellationRequested();
        var read = source.Read(_prefetched, 0, _prefetched.Length);
        if (read != _prefetched.Length)
            Array.Resize(ref _prefetched, Math.Max(0, read));
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        var available = _prefetched.Length - _position;
        var copied = Math.Min(count, available);
        if (copied > 0)
        {
            // NAudio's WaveBuffer exposes a float[] view over byte[] storage.
            // Array.Copy performs a runtime array-type check against that
            // overlay and throws; element assignment writes safely through it.
            for (var index = 0; index < copied; index++)
                buffer[offset + index] = _prefetched[_position + index];
            _position += copied;
        }
        return copied == count ? copied : copied + _source.Read(buffer, offset + copied, count - copied);
    }
}

internal sealed class StereoDownmixSampleProvider(ISampleProvider source) : ISampleProvider
{
    private readonly int _sourceChannels = source.WaveFormat.Channels;
    private float[] _sourceBuffer = [];
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);

    public int Read(float[] buffer, int offset, int count)
    {
        var requestedFrames = count / 2;
        var requiredSamples = requestedFrames * _sourceChannels;
        if (_sourceBuffer.Length < requiredSamples)
            _sourceBuffer = new float[requiredSamples];
        var sourceRead = source.Read(_sourceBuffer, 0, requiredSamples);
        var frames = sourceRead / _sourceChannels;
        for (var frame = 0; frame < frames; frame++)
        {
            var sourceOffset = frame * _sourceChannels;
            var left = 0f;
            var right = 0f;
            var leftCount = 0;
            var rightCount = 0;
            for (var channel = 0; channel < _sourceChannels; channel++)
            {
                if ((channel & 1) == 0)
                {
                    left += _sourceBuffer[sourceOffset + channel];
                    leftCount++;
                }
                else
                {
                    right += _sourceBuffer[sourceOffset + channel];
                    rightCount++;
                }
            }
            buffer[offset + frame * 2] = left / Math.Max(1, leftCount);
            buffer[offset + frame * 2 + 1] = rightCount == 0 ? buffer[offset + frame * 2] : right / rightCount;
        }
        return frames * 2;
    }
}
