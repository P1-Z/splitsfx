using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using TagLib.Id3v2;
using TagLib.Ogg;

namespace SplitSfx.Core;

/// <summary>
/// Reads descriptive tags without decoding audio samples. Every format-specific
/// reader is isolated so malformed tags cannot make an otherwise playable file
/// disappear from the library.
/// </summary>
public static class EmbeddedMetadataReader
{
    private const int MaxFieldLength = 16 * 1024;
    private const int MaxWaveMetadataChunk = 1024 * 1024;

    public static EmbeddedAudioMetadata Read(TagLib.File file, string path)
    {
        var fields = new MetadataFields();
        try { ReadCommonTag(file.Tag, fields); }
        catch { }
        try { ReadId3(file, fields); }
        catch { }
        try { ReadXiph(file, fields); }
        catch { }
        if (string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetExtension(path), ".wave", StringComparison.OrdinalIgnoreCase))
        {
            try { ReadWaveChunks(path, fields); }
            catch { }
        }

        return fields.Build(DescribeFormat(file.TagTypes));
    }

    public static EmbeddedAudioMetadata ReadTag(TagLib.Tag tag, string format)
    {
        ArgumentNullException.ThrowIfNull(tag);
        var fields = new MetadataFields();
        try { ReadCommonTag(tag, fields); }
        catch { }
        if (tag is TagLib.Id3v2.Tag id3)
        {
            try { ReadId3Tag(id3, fields); }
            catch { }
        }
        if (tag is XiphComment xiph)
        {
            try { ReadXiphComment(xiph, fields); }
            catch { }
        }
        return fields.Build(format);
    }

    private static void ReadCommonTag(TagLib.Tag tag, MetadataFields fields)
    {
        fields.Add("TITLE", tag.Title);
        fields.Add("TITLE SORT", tag.TitleSort);
        fields.Add("SUBTITLE", tag.Subtitle);
        fields.Add("DESCRIPTION", tag.Description);
        fields.Add("ALBUM", tag.Album);
        fields.Add("ALBUM SORT", tag.AlbumSort);
        fields.Add("GROUPING", tag.Grouping);
        fields.Add("COMMENT", tag.Comment);
        fields.Add("GENRE", tag.Genres);
        fields.Add("ARTIST", tag.Performers);
        fields.Add("ARTIST SORT", tag.PerformersSort);
        fields.Add("ARTIST ROLE", tag.PerformersRole);
        fields.Add("ALBUM ARTIST", tag.AlbumArtists);
        fields.Add("COMPOSER", tag.Composers);
        fields.Add("CONDUCTOR", tag.Conductor);
        fields.Add("PUBLISHER", tag.Publisher);
        fields.Add("COPYRIGHT", tag.Copyright);
        fields.Add("REMIXED BY", tag.RemixedBy);
        fields.Add("INITIAL KEY", tag.InitialKey);
        fields.Add("ISRC", tag.ISRC);
        fields.Add("LYRICS", tag.Lyrics);
    }

    private static void ReadId3(TagLib.File file, MetadataFields fields)
    {
        if (file.GetTag(TagLib.TagTypes.Id3v2, false) is not TagLib.Id3v2.Tag id3)
            return;

        ReadId3Tag(id3, fields);
    }

    private static void ReadId3Tag(TagLib.Id3v2.Tag id3, MetadataFields fields)
    {
        foreach (var frame in id3)
        {
            switch (frame)
            {
                case UserTextInformationFrame userText:
                    fields.Add(userText.Description, userText.Text);
                    break;
                case CommentsFrame comment:
                    fields.Add(string.IsNullOrWhiteSpace(comment.Description) ? "COMMENT" : comment.Description, comment.Text);
                    break;
                case TextInformationFrame text:
                    fields.Add(text.FrameId.ToString(), text.Text);
                    break;
            }
        }
    }

    private static void ReadXiph(TagLib.File file, MetadataFields fields)
    {
        if (file.GetTag(TagLib.TagTypes.Xiph, false) is not XiphComment xiph)
            return;

        ReadXiphComment(xiph, fields);
    }

    private static void ReadXiphComment(XiphComment xiph, MetadataFields fields)
    {
        foreach (var key in xiph)
            fields.Add(key, xiph.GetField(key));
    }

    private static void ReadWaveChunks(string path, MetadataFields fields)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.SequentialScan);
        Span<byte> header = stackalloc byte[12];
        if (!ReadExactly(stream, header)
            || !header[..4].SequenceEqual("RIFF"u8)
            || !header[8..].SequenceEqual("WAVE"u8))
            return;

        Span<byte> chunkHeader = stackalloc byte[8];
        while (stream.Position + chunkHeader.Length <= stream.Length)
        {
            if (!ReadExactly(stream, chunkHeader))
                break;
            var id = Encoding.ASCII.GetString(chunkHeader[..4]);
            var declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..]);
            var available = Math.Min((long)declaredLength, stream.Length - stream.Position);
            if (available < 0)
                break;
            var chunkDataStart = stream.Position;

            switch (id)
            {
                case "LIST" when available >= 4:
                    ReadInfoList(stream, available, fields);
                    break;
                case "bext":
                    ReadBroadcastExtension(stream, available, fields);
                    break;
                case "iXML":
                    ReadIxml(stream, available, fields);
                    break;
            }

            // Specialized readers may consume only a bounded prefix. Always
            // resume at the declared RIFF boundary, including word padding.
            stream.Position = Math.Min(stream.Length, chunkDataStart + available + (declaredLength & 1));
        }
    }

    private static void ReadInfoList(Stream stream, long length, MetadataFields fields)
    {
        var start = stream.Position;
        Span<byte> listType = stackalloc byte[4];
        if (!ReadExactly(stream, listType) || !listType.SequenceEqual("INFO"u8))
        {
            stream.Position = Math.Min(stream.Length, start + length);
            return;
        }

        var end = Math.Min(stream.Length, start + length);
        Span<byte> itemHeader = stackalloc byte[8];
        while (stream.Position + 8 <= end && ReadExactly(stream, itemHeader))
        {
            var key = Encoding.ASCII.GetString(itemHeader[..4]);
            var declared = BinaryPrimitives.ReadUInt32LittleEndian(itemHeader[4..]);
            var readable = (int)Math.Min(Math.Min((long)declared, end - stream.Position), MaxFieldLength);
            var bytes = new byte[Math.Max(0, readable)];
            if (!ReadExactly(stream, bytes))
                break;
            fields.Add(key, DecodeText(bytes));
            var remaining = Math.Min(end - stream.Position, Math.Max(0, (long)declared - readable));
            stream.Position += remaining;
            if ((declared & 1) != 0 && stream.Position < end)
                stream.Position++;
        }
        stream.Position = end;
    }

    private static void ReadBroadcastExtension(Stream stream, long length, MetadataFields fields)
    {
        var readable = (int)Math.Min(length, 64 * 1024);
        var bytes = new byte[Math.Max(0, readable)];
        if (!ReadExactly(stream, bytes))
            return;
        fields.Add("BEXT DESCRIPTION", DecodeFixed(bytes, 0, 256));
        fields.Add("BEXT ORIGINATOR", DecodeFixed(bytes, 256, 32));
        fields.Add("BEXT ORIGINATOR REFERENCE", DecodeFixed(bytes, 288, 32));
        if (bytes.Length > 602)
            fields.Add("BEXT CODING HISTORY", DecodeFixed(bytes, 602, bytes.Length - 602));
        var remaining = Math.Min(stream.Length - stream.Position, Math.Max(0, length - readable));
        stream.Position += remaining;
    }

    private static void ReadIxml(Stream stream, long length, MetadataFields fields)
    {
        var readable = (int)Math.Min(length, MaxWaveMetadataChunk);
        var bytes = new byte[Math.Max(0, readable)];
        if (!ReadExactly(stream, bytes))
            return;
        var xml = DecodeText(bytes, MaxWaveMetadataChunk);
        if (xml.Length > 0)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxWaveMetadataChunk
            };
            using var textReader = new StringReader(xml);
            using var xmlReader = XmlReader.Create(textReader, settings);
            var document = XDocument.Load(xmlReader, LoadOptions.None);
            foreach (var element in document.Descendants().Where(element => !element.HasElements).Take(256))
                fields.Add($"IXML {element.Name.LocalName}", element.Value);
        }
        var remaining = Math.Min(stream.Length - stream.Position, Math.Max(0, length - readable));
        stream.Position += remaining;
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = stream.Read(buffer[read..]);
            if (count == 0)
                return false;
            read += count;
        }
        return true;
    }

    private static string DecodeFixed(byte[] bytes, int offset, int count)
    {
        if (offset >= bytes.Length || count <= 0)
            return string.Empty;
        return DecodeText(bytes.AsSpan(offset, Math.Min(count, bytes.Length - offset)));
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes, int maxLength = MaxFieldLength)
    {
        var terminator = bytes.IndexOf((byte)0);
        if (terminator >= 0)
            bytes = bytes[..terminator];
        if (bytes.IsEmpty)
            return string.Empty;
        try
        {
            var utf8 = new UTF8Encoding(false, true).GetString(bytes);
            return Clean(utf8, maxLength);
        }
        catch (DecoderFallbackException)
        {
            return Clean(Encoding.Latin1.GetString(bytes), maxLength);
        }
    }

    private static string Clean(string? value, int maxLength = MaxFieldLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        var wasSpace = false;
        foreach (var character in value)
        {
            if (builder.Length >= maxLength)
                break;
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                if (!wasSpace && builder.Length > 0)
                    builder.Append(' ');
                wasSpace = true;
            }
            else
            {
                builder.Append(character);
                wasSpace = false;
            }
        }
        return builder.ToString().Trim();
    }

    private static string DescribeFormat(TagLib.TagTypes types)
    {
        var names = new List<string>();
        if ((types & TagLib.TagTypes.RiffInfo) != 0) names.Add("RIFF INFO");
        if ((types & TagLib.TagTypes.Id3v2) != 0) names.Add("ID3V2");
        if ((types & TagLib.TagTypes.Id3v1) != 0) names.Add("ID3V1");
        if ((types & TagLib.TagTypes.Xiph) != 0) names.Add("VORBIS COMMENT");
        if ((types & TagLib.TagTypes.Apple) != 0) names.Add("APPLE");
        if ((types & TagLib.TagTypes.FlacMetadata) != 0) names.Add("FLAC");
        return string.Join(" + ", names);
    }

    private sealed class MetadataFields
    {
        private const int MaxStoredCharacters = 32 * 1024;
        private readonly Dictionary<string, List<string>> _buckets = new(StringComparer.OrdinalIgnoreCase)
        {
            ["title"] = [], ["description"] = [], ["keywords"] = [], ["category"] = [],
            ["creator"] = [], ["comment"] = [], ["other"] = []
        };
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private int _storedCharacters;

        public void Add(string? key, IEnumerable<string>? values)
        {
            if (values is null)
                return;
            foreach (var value in values)
                Add(key, value);
        }

        public void Add(string? key, string? value)
        {
            var cleaned = Clean(value);
            if (cleaned.Length == 0)
                return;
            var remaining = MaxStoredCharacters - _storedCharacters;
            if (remaining <= 0)
                return;
            if (cleaned.Length > remaining)
                cleaned = cleaned[..remaining];
            var normalizedKey = Clean(key).ToUpperInvariant();
            var identity = normalizedKey + "\0" + cleaned;
            if (!_seen.Add(identity))
                return;
            _buckets[Classify(normalizedKey)].Add(cleaned);
            _storedCharacters += cleaned.Length;
        }

        public EmbeddedAudioMetadata Build(string format)
        {
            var title = Join("title");
            var description = Join("description");
            var keywords = Join("keywords");
            var category = Join("category");
            var creator = Join("creator");
            var comment = Join("comment");
            var search = string.Join(' ', _buckets.Values.SelectMany(values => values).Distinct(StringComparer.OrdinalIgnoreCase));
            var summaryValues = new[] { description, keywords, category, title }
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var summary = string.Join("  ·  ", summaryValues);
            if (summary.Length > 360)
                summary = summary[..357] + "...";
            return new EmbeddedAudioMetadata(title, description, keywords, category, creator, comment, search, summary, format);
        }

        private string Join(string bucket) => string.Join("; ", _buckets[bucket].Distinct(StringComparer.OrdinalIgnoreCase));

        private static string Classify(string key)
        {
            if (ContainsAny(key, "TITLE", "NAME", "INAM")) return "title";
            if (ContainsAny(key, "DESCRIPTION", "DESC", "SUBJECT", "ISBJ", "NOTE", "BWF_DESCRIPTION")) return "description";
            if (ContainsAny(key, "KEYWORD", "KEYWORDS", "IKEY", "TAG", "GENRE", "THEME")) return "keywords";
            if (ContainsAny(key, "CATEGORY", "SUBCATEGORY", "GROUPING", "ALBUM", "PROJECT")) return "category";
            if (ContainsAny(key, "ARTIST", "CREATOR", "ORIGINATOR", "PUBLISHER", "COMPOSER", "CONDUCTOR", "LIBRARY")) return "creator";
            if (ContainsAny(key, "COMMENT", "ICMT", "LYRICS")) return "comment";
            return "other";
        }

        private static bool ContainsAny(string value, params string[] candidates) =>
            candidates.Any(candidate => value.Contains(candidate, StringComparison.OrdinalIgnoreCase));
    }
}
