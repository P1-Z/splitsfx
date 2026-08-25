using SplitSfx.Core;
using Microsoft.Data.Sqlite;
using System.Diagnostics;

namespace SplitSfx.Tests;

public sealed class LibraryDatabaseTests : IDisposable
{
    private readonly string _temporaryDirectory = Path.Combine(Path.GetTempPath(), "SplitSfx.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FullTextSearch_CoversFilenameDirectoryTagsAndKeywords()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "library.db"));
        await database.InitializeAsync();
        var root = await database.AddRootAsync(_temporaryDirectory);
        var filePath = Path.Combine(_temporaryDirectory, "Impacts", "Heavy_Metal_Hit.wav");
        var metadata = new AudioMetadata(
            root.Id, filePath, "Heavy_Metal_Hit.wav", ".wav", Path.GetDirectoryName(filePath)!,
            1.25, 48000, 2, 2048, DateTime.UtcNow.Ticks, "industrial collision",
            string.Empty, string.Empty, string.Empty, string.Empty,
            string.Empty, string.Empty, string.Empty, string.Empty,
            FileStatus.Available, null, "test");
        await database.UpsertBatchAsync([metadata]);

        var byName = await database.SearchAsync("metal hit", null);
        Assert.Single(byName);

        var byDirectory = await database.SearchAsync("impacts", null);
        Assert.Single(byDirectory);

        var byKeywords = await database.SearchAsync("industrial", null);
        Assert.Single(byKeywords);

        await database.SetTagsAsync(byName[0].Id, "favorite trailer");
        var byTags = await database.SearchAsync("trailer", null);
        Assert.Single(byTags);
        Assert.Equal("Heavy_Metal_Hit.wav", byTags[0].FileName);
    }

    [Fact]
    public async Task DirectoryFilter_DoesNotLeakSiblingResults()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "library.db"));
        await database.InitializeAsync();
        var root = await database.AddRootAsync(_temporaryDirectory);
        var a = Path.Combine(_temporaryDirectory, "Foley", "Metal", "a.wav");
        var b = Path.Combine(_temporaryDirectory, "Foley", "Cloth", "b.wav");
        await database.UpsertBatchAsync([
            Metadata(root.Id, a),
            Metadata(root.Id, b)
        ]);

        var results = await database.SearchAsync(string.Empty, Path.Combine(_temporaryDirectory, "Foley", "Metal"));
        Assert.Single(results);
        Assert.Equal("a.wav", results[0].FileName);
    }

    [Fact]
    public async Task MultiwordSearch_TreatsStructuredMetadataAsFirstClassSearchText()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "metadata.db"));
        await database.InitializeAsync();
        var root = await database.AddRootAsync(_temporaryDirectory);
        var path = Path.Combine(_temporaryDirectory, "Library", "000128.wav");
        var metadata = new AudioMetadata(
            root.Id, path, "000128.wav", ".wav", Path.GetDirectoryName(path)!,
            0.75, 48000, 1, 100, DateTime.UtcNow.Ticks,
            "wet organic body impact blood flesh gore",
            string.Empty, "Wet organic body impact", "blood; flesh; gore", "Body",
            "Creature Library", string.Empty, "Wet organic body impact · blood · flesh · gore", "RIFF INFO + BEXT",
            FileStatus.Available, null, "test");
        await database.UpsertBatchAsync([metadata]);

        Assert.Equal("000128.wav", Assert.Single(await database.SearchAsync("wet flesh", null)).FileName);
        Assert.Equal("000128.wav", Assert.Single(await database.SearchAsync("organic body", null)).FileName);
        Assert.Empty(await database.SearchAsync("wet metal", null));
    }

    [Fact]
    public async Task FtsQuery_RemainsFastAcrossLargeIndex()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "library.db"));
        await database.InitializeAsync();
        var root = await database.AddRootAsync(_temporaryDirectory);
        var items = Enumerable.Range(0, 20_000).Select(index =>
        {
            var name = index % 137 == 0 ? $"metal_impact_{index:00000}.wav" : $"ambience_{index:00000}.wav";
            return Metadata(root.Id, Path.Combine(_temporaryDirectory, "Pack", name));
        }).ToArray();
        await database.UpsertBatchAsync(items);

        var stopwatch = Stopwatch.StartNew();
        var results = await database.SearchAsync("metal impact", null);
        stopwatch.Stop();

        Assert.Equal(146, results.Count);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"FTS query took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task Initialize_RestoresRecordsThatAnOlderVersionMarkedOffline()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var databasePath = Path.Combine(_temporaryDirectory, "legacy.db");
        var database = new LibraryDatabase(databasePath);
        await database.InitializeAsync();
        var root = await database.AddRootAsync(_temporaryDirectory);
        var path = Path.Combine(_temporaryDirectory, "Legacy", "stuck.wav");
        await database.UpsertBatchAsync([Metadata(root.Id, path)]);

        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE audio_files SET status = 'missing', last_error = 'Library root is offline';
                PRAGMA user_version = 2;
                """;
            await command.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var reopened = new LibraryDatabase(databasePath);
        await reopened.InitializeAsync();

        var restored = Assert.Single(await reopened.SearchAsync("stuck", null));
        Assert.Equal(FileStatus.Available, restored.Status);
        Assert.Null(restored.LastError);
        Assert.True(restored.IsAvailable);
    }

    [Fact]
    public async Task Search_ReportsFilesOfAnUnavailableRootAsOfflineWithoutChangingTheirRecords()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "availability.db"));
        await database.InitializeAsync();
        var root = await database.AddRootAsync(_temporaryDirectory);
        await database.UpsertBatchAsync([Metadata(root.Id, Path.Combine(_temporaryDirectory, "Pack", "hit.wav"))]);

        await database.SetRootAvailabilityAsync(root.Id, false);
        var offline = Assert.Single(await database.SearchAsync("hit", null));
        Assert.Equal(FileStatus.Available, offline.Status);
        Assert.False(offline.IsAvailable);
        var offlineStats = await database.GetStatsAsync();
        Assert.Equal(0, offlineStats.AvailableFiles);
        Assert.Equal(1, offlineStats.MissingFiles);

        await database.SetRootAvailabilityAsync(root.Id, true);
        Assert.True(Assert.Single(await database.SearchAsync("hit", null)).IsAvailable);
        Assert.Equal(1, (await database.GetStatsAsync()).AvailableFiles);
    }

    private static AudioMetadata Metadata(long rootId, string path) => new(
        rootId, path, Path.GetFileName(path), ".wav", Path.GetDirectoryName(path)!,
        1, 48000, 1, 100, DateTime.UtcNow.Ticks, string.Empty,
        string.Empty, string.Empty, string.Empty, string.Empty,
        string.Empty, string.Empty, string.Empty, string.Empty,
        FileStatus.Available, null, "test");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
    }
}
