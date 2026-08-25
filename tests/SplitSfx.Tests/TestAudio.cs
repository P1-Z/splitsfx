using System.Text;

namespace SplitSfx.Tests;

internal static class TestAudio
{
    public static void WriteSineWave(string path, double seconds = 1, int sampleRate = 48000, double frequency = 440)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sampleCount = checked((int)(seconds * sampleRate));
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + sampleCount * 2);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(sampleCount * 2);
        for (var index = 0; index < sampleCount; index++)
        {
            var sample = Math.Sin(2 * Math.PI * frequency * index / sampleRate) * 0.8;
            writer.Write((short)Math.Round(sample * short.MaxValue));
        }
    }

    public static void AppendWaveMetadata(
        string path,
        IReadOnlyDictionary<string, string>? info = null,
        string? broadcastDescription = null,
        string? ixml = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Position = stream.Length;
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

        if (info is { Count: > 0 })
        {
            using var payload = new MemoryStream();
            using (var payloadWriter = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
            {
                payloadWriter.Write(Encoding.ASCII.GetBytes("INFO"));
                foreach (var (key, value) in info)
                {
                    var id = (key + "    ")[..4];
                    var bytes = Encoding.UTF8.GetBytes(value + "\0");
                    payloadWriter.Write(Encoding.ASCII.GetBytes(id));
                    payloadWriter.Write(bytes.Length);
                    payloadWriter.Write(bytes);
                    if ((bytes.Length & 1) != 0)
                        payloadWriter.Write((byte)0);
                }
            }
            WriteChunk(writer, "LIST", payload.ToArray());
        }

        if (!string.IsNullOrWhiteSpace(broadcastDescription))
        {
            var bext = new byte[602];
            Encoding.UTF8.GetBytes(broadcastDescription.AsSpan(), bext.AsSpan(0, Math.Min(256, Encoding.UTF8.GetByteCount(broadcastDescription))));
            WriteChunk(writer, "bext", bext);
        }

        if (!string.IsNullOrWhiteSpace(ixml))
            WriteChunk(writer, "iXML", Encoding.UTF8.GetBytes(ixml));

        writer.Flush();
        stream.Position = 4;
        writer.Write(checked((int)(stream.Length - 8)));
    }

    private static void WriteChunk(BinaryWriter writer, string id, byte[] payload)
    {
        writer.Write(Encoding.ASCII.GetBytes(id));
        writer.Write(payload.Length);
        writer.Write(payload);
        if ((payload.Length & 1) != 0)
            writer.Write((byte)0);
    }
}
