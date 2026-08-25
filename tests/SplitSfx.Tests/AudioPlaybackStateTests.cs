using NAudio.Wave;
using SplitSfx.Audio;

namespace SplitSfx.Tests;

public sealed class AudioPlaybackStateTests : IDisposable
{
    private readonly string _temporaryDirectory = Path.Combine(Path.GetTempPath(), "SplitSfx.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Pause_RemainsPaused_AndNeverRestartsAfterTenSeconds()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var sourcePath = Path.Combine(_temporaryDirectory, "pause.wav");
        TestAudio.WriteSineWave(sourcePath, 12);
        var outputs = new List<FakeWavePlayer>();
        using var service = new AudioPlaybackService(() => AddOutput(outputs));

        Assert.True(await service.PlayAsync(sourcePath, 0, 11));
        var output = Assert.Single(outputs);
        Assert.Equal(AudioPlaybackState.Playing, service.State);
        Assert.True(service.Pause());
        Assert.Equal(AudioPlaybackState.Paused, service.State);
        var callsAtPause = output.PlayCalls;

        await Task.Delay(TimeSpan.FromSeconds(10));

        Assert.Equal(AudioPlaybackState.Paused, service.State);
        Assert.Equal(callsAtPause, output.PlayCalls);
        Assert.True(service.Resume());
        Assert.Equal(callsAtPause, output.PlayCalls);
    }

    [Fact]
    public async Task PauseAndStop_RampSmoothlyToSilence_InsteadOfCreatingAnOutputDiscontinuity()
    {
        var outputs = new List<FakeWavePlayer>();
        using var service = new AudioPlaybackService(
            () => AddOutput(outputs),
            _ => new ConstantWaveStream(48000 * 2));

        Assert.True(await service.PlayAsync("constant.wav", 0, 1));
        var output = Assert.Single(outputs);
        var playing = ToFloats(output.Read(8192));
        var finalPlayingSample = playing[^2];

        Assert.True(service.Pause());
        var paused = ToFloats(output.ReadPrefilled(8192));
        AssertSmoothRampToSilence(finalPlayingSample, paused);
        Assert.All(ToFloats(output.ReadPrefilled(8192)), sample => Assert.Equal(0, sample));

        Assert.True(service.Resume());
        output.Read(8192);
        var beforeStop = ToFloats(output.Read(8192));
        service.Stop();
        var stopped = ToFloats(output.ReadPrefilled(8192));
        AssertSmoothRampToSilence(beforeStop[^2], stopped);
        Assert.All(ToFloats(output.ReadPrefilled(8192)), sample => Assert.Equal(0, sample));
    }

    [Fact]
    public async Task StalePendingOpen_CannotStartAfterStop()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var sourcePath = Path.Combine(_temporaryDirectory, "delayed.wav");
        TestAudio.WriteSineWave(sourcePath, 1);
        using var openStarted = new ManualResetEventSlim();
        using var allowOpen = new ManualResetEventSlim();
        var outputs = new List<FakeWavePlayer>();
        using var service = new AudioPlaybackService(
            () => AddOutput(outputs),
            path =>
            {
                openStarted.Set();
                allowOpen.Wait(TimeSpan.FromSeconds(5));
                return AudioReaderFactory.Open(path);
            });

        await service.WarmUpAsync();
        var pending = service.PlayAsync(sourcePath, 0, 0.5);
        Assert.True(openStarted.Wait(TimeSpan.FromSeconds(2)));
        var output = Assert.Single(outputs);
        var callsBeforeStop = output.PlayCalls;
        service.Stop();
        allowOpen.Set();

        Assert.False(await pending);
        Assert.Equal(AudioPlaybackState.Stopped, service.State);
        Assert.Equal(callsBeforeStop, output.PlayCalls);
    }

    [Fact]
    public async Task RapidSwitching_LeavesOnlyLatestSession_WithoutOverlap()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var firstPath = Path.Combine(_temporaryDirectory, "first.wav");
        var secondPath = Path.Combine(_temporaryDirectory, "second.wav");
        var thirdPath = Path.Combine(_temporaryDirectory, "third.wav");
        TestAudio.WriteSineWave(firstPath, 1);
        TestAudio.WriteSineWave(secondPath, 1);
        TestAudio.WriteSineWave(thirdPath, 1);
        var outputs = new List<FakeWavePlayer>();
        using var service = new AudioPlaybackService(() => AddOutput(outputs));

        Assert.True(await service.PlayAsync(firstPath, 0, 1));
        Assert.True(await service.PlayAsync(secondPath, 0, 1));
        Assert.True(await service.PlayAsync(thirdPath, 0, 1));

        var output = Assert.Single(outputs);
        Assert.False(output.IsDisposed);
        Assert.Equal(0, output.StopCalls);
        Assert.Equal(1, output.PlayCalls); // the device clock starts once and remains alive
        Assert.Equal(AudioPlaybackState.Playing, service.State);
        File.Move(firstPath, firstPath + ".moved"); // the replaced source reader released its file handle
        File.Move(secondPath, secondPath + ".moved");
    }

    [Fact]
    public async Task VeryShortClip_IsSubmittedWithoutPausingTheOutputBeforeItCanDrain()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var sourcePath = Path.Combine(_temporaryDirectory, "short.wav");
        TestAudio.WriteSineWave(sourcePath, 0.01);
        var outputs = new List<FakeWavePlayer>();
        using var service = new AudioPlaybackService(() => AddOutput(outputs));

        Assert.True(await service.PlayAsync(sourcePath, 0, 0.01));
        var output = Assert.Single(outputs);
        var firstBuffer = output.Read(4096);
        var secondBuffer = output.Read(4096);
        await Task.Delay(50);

        Assert.Contains(firstBuffer, value => value != 0);
        Assert.All(secondBuffer, value => Assert.Equal((byte)0, value));
        Assert.Equal(0, output.PauseCalls);
        Assert.Equal(AudioPlaybackState.Stopped, service.State);
    }

    [Fact]
    public async Task DecoderWithUnknownDuration_UsesIndexedRequestedEndAndStillPlays()
    {
        var outputs = new List<FakeWavePlayer>();
        using var service = new AudioPlaybackService(
            () => AddOutput(outputs),
            _ => new UnknownDurationWaveStream(4800));

        Assert.True(await service.PlayAsync("decoder-duration-is-zero.flac", 0, 0.05));
        var buffer = Assert.Single(outputs).Read(8192);

        Assert.Contains(buffer, value => value != 0);
        Assert.Equal(AudioPlaybackState.Playing, service.State);
    }

    private static FakeWavePlayer AddOutput(List<FakeWavePlayer> outputs)
    {
        var output = new FakeWavePlayer();
        outputs.Add(output);
        return output;
    }

    private static float[] ToFloats(byte[] bytes)
    {
        var samples = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
        return samples;
    }

    private static void AssertSmoothRampToSilence(float previousSample, float[] samples)
    {
        const int channels = 2;
        const int transitionFrames = 16; // 0.33 ms at the fixed 48 kHz output rate
        Assert.NotEqual(0, previousSample);
        Assert.NotEqual(0, samples[0]);
        Assert.True(Math.Abs(samples[0] - previousSample) < 0.01f);
        var previousMagnitude = Math.Abs(samples[0]);
        for (var frame = 1; frame < transitionFrames; frame++)
        {
            var magnitude = Math.Abs(samples[frame * channels]);
            Assert.True(magnitude <= previousMagnitude + 0.000001f);
            previousMagnitude = magnitude;
        }
        Assert.All(samples.Skip(transitionFrames * channels), sample => Assert.Equal(0, sample));
    }

    public void Dispose()
    {
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
    }

    private sealed class FakeWavePlayer : IWavePlayer
    {
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public PlaybackState PlaybackState { get; private set; } = PlaybackState.Stopped;
        public WaveFormat OutputWaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public float Volume { get; set; } = 1;
        public int PlayCalls { get; private set; }
        public int PauseCalls { get; private set; }
        public int StopCalls { get; private set; }
        public bool IsDisposed { get; private set; }
        private IWaveProvider? Provider { get; set; }

        public void Init(IWaveProvider waveProvider)
        {
            Provider = waveProvider;
            OutputWaveFormat = waveProvider.WaveFormat;
        }

        public byte[] Read(int count)
        {
            var buffer = new byte[count];
            Provider?.Read(buffer, 0, count);
            return buffer;
        }

        public byte[] ReadPrefilled(int count)
        {
            var buffer = Enumerable.Repeat((byte)0x5A, count).ToArray();
            Provider?.Read(buffer, 0, count);
            return buffer;
        }

        public void Play()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            PlayCalls++;
            PlaybackState = PlaybackState.Playing;
        }

        public void Pause()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            PauseCalls++;
            PlaybackState = PlaybackState.Paused;
        }

        public void Stop()
        {
            if (IsDisposed)
                return;
            StopCalls++;
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }

        public void Dispose()
        {
            IsDisposed = true;
            PlaybackState = PlaybackState.Stopped;
        }
    }

    private sealed class UnknownDurationWaveStream(int samples) : WaveStream
    {
        private readonly byte[] _data = CreateSamples(samples);
        private long _position;

        public override WaveFormat WaveFormat { get; } = new(48000, 16, 1);
        // Some Media Foundation decoders behave like this: samples are
        // readable even though the stream cannot report its total length.
        public override long Length => 0;
        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, _data.Length);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Max(0, _data.Length - (int)_position);
            var copied = Math.Min(count, available);
            Array.Copy(_data, (int)_position, buffer, offset, copied);
            _position += copied;
            return copied;
        }

        private static byte[] CreateSamples(int count)
        {
            var bytes = new byte[count * sizeof(short)];
            for (var index = 0; index < count; index++)
            {
                var sample = (short)(Math.Sin(index * Math.PI / 12) * short.MaxValue * 0.5);
                BitConverter.TryWriteBytes(bytes.AsSpan(index * sizeof(short), sizeof(short)), sample);
            }
            return bytes;
        }
    }

    private sealed class ConstantWaveStream(int samples) : WaveStream
    {
        private readonly byte[] _data = CreateSamples(samples);
        private long _position;

        public override WaveFormat WaveFormat { get; } = new(48000, 16, 1);
        public override long Length => _data.Length;
        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, _data.Length);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Max(0, _data.Length - (int)_position);
            var copied = Math.Min(count, available);
            Array.Copy(_data, (int)_position, buffer, offset, copied);
            _position += copied;
            return copied;
        }

        private static byte[] CreateSamples(int count)
        {
            var bytes = new byte[count * sizeof(short)];
            for (var index = 0; index < count; index++)
                BitConverter.TryWriteBytes(bytes.AsSpan(index * sizeof(short), sizeof(short)), (short)16000);
            return bytes;
        }
    }
}
