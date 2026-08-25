using NAudio.Vorbis;
using NAudio.Wave;

namespace SplitSfx.Audio;

public static class AudioReaderFactory
{
    public static WaveStream Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("The audio source is unavailable.", path);

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ogg" => new VorbisWaveReader(path),
            ".wav" or ".wave" or ".mp3" or ".flac" or ".m4a" or ".mp4" or ".aac" => new AudioFileReader(path),
            _ => throw new NotSupportedException($"Unsupported audio format: {Path.GetExtension(path)}")
        };
    }

    public static ISampleProvider AsSampleProvider(WaveStream reader) =>
        reader is ISampleProvider provider ? provider : reader.ToSampleProvider();
}
