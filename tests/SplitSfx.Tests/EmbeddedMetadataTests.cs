using Microsoft.Data.Sqlite;
using SplitSfx.Core;

namespace SplitSfx.Tests;

public sealed class EmbeddedMetadataTests : IDisposable
{
    private readonly string _temporaryDirectory = Path.Combine(Path.GetTempPath(), "SplitSfx.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task WavMetadata_IsPersistedAndSearchableWithoutDescriptiveFilename()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var audioPath = Path.Combine(_temporaryDirectory, "000128.wav");
        TestAudio.WriteSineWave(audioPath, 0.1);
        TestAudio.AppendWaveMetadata(
            audioPath,
            new Dictionary<string, string>
            {
                ["IKEY"] = "blood, flesh, gore, dismemberment",
                ["ICMT"] = "wet body impact"
            },
            broadcastDescription: "Wet organic body impact",
            ixml: "<BWFXML><PROJECT>Creature Foley</PROJECT><NOTE>viscous tissue hit</NOTE></BWFXML>");

        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "index.db"));
        await database.InitializeAsync();
        await using var indexer = new LibraryIndexer(database);
        await indexer.StartAsync();
        await indexer.AddRootAsync(_temporaryDirectory);

        foreach (var query in new[] { "blood", "flesh", "wet body", "viscous tissue", "000128" })
        {
            var result = Assert.Single(await database.SearchAsync(query, null));
            Assert.Equal("000128.wav", result.FileName);
        }

        var indexed = Assert.Single(await database.SearchAsync("gore", null));
        Assert.Contains("blood", indexed.MetadataKeywords, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("wet", indexed.MetadataSummary, StringComparison.OrdinalIgnoreCase);
        Assert.True(indexed.MetadataFormat.Contains("RIFF", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MalformedWaveMetadata_DoesNotPreventBasicTagsFromBeingRead()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var audioPath = Path.Combine(_temporaryDirectory, "broken-tags.wav");
        TestAudio.WriteSineWave(audioPath, 0.1);
        using (var stream = new FileStream(audioPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var writer = new BinaryWriter(stream))
        {
            stream.Position = stream.Length;
            writer.Write(System.Text.Encoding.ASCII.GetBytes("iXML"));
            writer.Write(int.MaxValue);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("<broken"));
            stream.Position = 4;
            writer.Write(checked((int)(stream.Length - 8)));
        }

        using var tagFile = TagLib.File.Create(audioPath, TagLib.ReadStyle.Average);
        var metadata = EmbeddedMetadataReader.Read(tagFile, audioPath);
        Assert.NotNull(metadata);
    }

    [Fact]
    public void Mp3Id3_UserTextDescriptionAndCommentsAreNormalized()
    {
        var tag = new TagLib.Id3v2.Tag
        {
            Title = "Anonymous source",
            Description = "Wet body impact",
            Comment = "Creature dismemberment"
        };
        var keywords = new TagLib.Id3v2.UserTextInformationFrame("KEYWORDS")
        {
            Text = ["blood", "flesh", "gore"]
        };
        tag.AddFrame(keywords);

        var metadata = EmbeddedMetadataReader.ReadTag(tag, "ID3V2");

        Assert.Contains("blood", metadata.Keywords, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("wet body", metadata.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dismemberment", metadata.SearchText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("OGG VORBIS COMMENT")]
    [InlineData("FLAC VORBIS COMMENT")]
    public void VorbisComments_CustomFieldsAreNormalizedForOggAndFlac(string format)
    {
        var tag = new TagLib.Ogg.XiphComment
        {
            Title = "Opaque asset number",
            Description = "Wet organic impact"
        };
        tag.SetField("KEYWORDS", ["blood", "flesh", "gore"]);
        tag.SetField("CATEGORY", ["Body", "Creature"]);
        tag.SetField("LIBRARY", ["Practical Gore Collection"]);

        var metadata = EmbeddedMetadataReader.ReadTag(tag, format);

        Assert.Contains("flesh", metadata.Keywords, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Creature", metadata.Category, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Practical Gore", metadata.Creator, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
    }
}
