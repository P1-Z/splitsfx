using SplitSfx.Core;
using Microsoft.Data.Sqlite;

namespace SplitSfx.Tests;

public sealed class LibraryIndexerTests : IAsyncLifetime
{
    private readonly string _temporaryDirectory = Path.Combine(Path.GetTempPath(), "SplitSfx.Tests", Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Scanner_IndexesNestedAudioProgressively_AndIgnoresOtherFiles()
    {
        var audioPath = Path.Combine(_temporaryDirectory, "Foley", "Metal", "impact.wav");
        TestAudio.WriteSineWave(audioPath, 0.25);
        await File.WriteAllTextAsync(Path.Combine(_temporaryDirectory, "readme.txt"), "not audio");
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "index.db"));
        await database.InitializeAsync();
        await using var indexer = new LibraryIndexer(database);
        await indexer.StartAsync();
        var completion = new TaskCompletionSource<IndexProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        indexer.ProgressChanged += (_, progress) =>
        {
            if (progress.IsComplete)
                completion.TrySetResult(progress);
        };

        await indexer.AddRootAsync(_temporaryDirectory);
        var finished = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, finished.Indexed);
        Assert.Equal(0, finished.Errors);

        var results = await database.SearchAsync("impact", null);
        var result = Assert.Single(results);
        Assert.InRange(result.DurationSeconds, 0.24, 0.26);
        Assert.Equal(48000, result.SampleRate);
        Assert.Equal(1, result.Channels);
    }

    [Fact]
    public async Task ProgressiveAdd_PublishesPlayablePathsBeforeMetadataScanCompletes()
    {
        var rootPath = Path.Combine(_temporaryDirectory, "ProgressiveLibrary");
        for (var index = 0; index < 150; index++)
            TestAudio.WriteSineWave(Path.Combine(rootPath, $"sound-{index:000}.wav"), 0.01);

        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "progressive-index", "index.db"));
        await database.InitializeAsync();
        await using var indexer = new LibraryIndexer(database);
        await indexer.StartAsync();
        var publishedBeforeCompletion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<IndexProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = false;
        indexer.ProgressChanged += (_, progress) =>
        {
            if (progress.IsComplete)
            {
                completed = true;
                completion.TrySetResult(progress);
            }
        };
        indexer.LibraryChanged += (_, _) =>
        {
            if (completed)
                return;
            var visible = database.SearchAsync("sound", null).GetAwaiter().GetResult().Count;
            if (visible > 0)
                publishedBeforeCompletion.TrySetResult(visible);
        };

        var root = await indexer.AddRootProgressiveAsync(rootPath);

        Assert.Equal(rootPath, root.Path);
        Assert.InRange(await publishedBeforeCompletion.Task.WaitAsync(TimeSpan.FromSeconds(10)), 1, 150);
        var finished = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(150, finished.Total);
        Assert.Equal(150, (await database.SearchAsync("sound", null, limit: 1000)).Count);
    }

    [Fact]
    public async Task ChangedDirectory_IndexesNewFileWithoutReplacingUnchangedRecord()
    {
        var rootPath = Path.Combine(_temporaryDirectory, "IncrementalLibrary");
        var originalPath = Path.Combine(rootPath, "original.wav");
        TestAudio.WriteSineWave(originalPath, 0.05);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "incremental-index", "index.db"));
        await database.InitializeAsync();
        await using (var firstRun = new LibraryIndexer(database))
        {
            await firstRun.StartAsync();
            await firstRun.AddRootAsync(rootPath);
        }
        var original = Assert.Single(await database.SearchAsync("original", null));
        await database.SetTagsAsync(original.Id, "preserved user tag");

        TestAudio.WriteSineWave(Path.Combine(rootPath, "newly-added.wav"), 0.05);
        await using (var secondRun = new LibraryIndexer(database))
            await secondRun.StartAsync();

        var unchanged = Assert.Single(await database.SearchAsync("original", null));
        Assert.Equal(original.Id, unchanged.Id);
        Assert.Equal("preserved user tag", unchanged.Tags);
        Assert.Single(await database.SearchAsync("newly-added", null));
    }

    [Fact]
    public async Task StartupValidation_PreservesUnchangedRecords_AndMarksDeletedFilesMissing()
    {
        var rootPath = Path.Combine(_temporaryDirectory, "Library");
        var retainedPath = Path.Combine(rootPath, "Foley", "retained.wav");
        var deletedPath = Path.Combine(rootPath, "Foley", "deleted.wav");
        TestAudio.WriteSineWave(retainedPath, 0.25);
        TestAudio.WriteSineWave(deletedPath, 0.25);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "index.db"));
        await database.InitializeAsync();
        await using (var firstRun = new LibraryIndexer(database))
        {
            await firstRun.StartAsync();
            await firstRun.AddRootAsync(rootPath);
        }

        var retained = Assert.Single(await database.SearchAsync("retained", null));
        await database.SetTagsAsync(retained.Id, "keep-this-tag");
        File.Delete(deletedPath);

        IndexProgress? completion = null;
        await using (var secondRun = new LibraryIndexer(database))
        {
            secondRun.ProgressChanged += (_, progress) =>
            {
                if (progress.IsComplete)
                    completion = progress;
            };
            await secondRun.StartAsync();
        }

        Assert.NotNull(completion);
        Assert.Equal(1, completion.Total);
        Assert.True(completion.IsComplete);
        Assert.Equal("keep-this-tag", Assert.Single(await database.SearchAsync("retained", null)).Tags);
        var deleted = Assert.Single(await database.SearchAsync("deleted", null));
        Assert.Equal(FileStatus.Missing, deleted.Status);
    }

    [Fact]
    public async Task StartupValidation_UsesFastPathWhenDirectoryStateIsUnchanged()
    {
        var rootPath = Path.Combine(_temporaryDirectory, "FastLibrary");
        var audioPath = Path.Combine(rootPath, "Ambience", "room.wav");
        TestAudio.WriteSineWave(audioPath, 0.25);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "fast-index", "index.db"));
        await database.InitializeAsync();
        await using (var firstRun = new LibraryIndexer(database))
        {
            await firstRun.StartAsync();
            await firstRun.AddRootAsync(rootPath);
        }

        var phases = new List<string>();
        await using (var secondRun = new LibraryIndexer(database))
        {
            secondRun.ProgressChanged += (_, progress) => phases.Add(progress.Phase);
            await secondRun.StartAsync();
        }

        Assert.Contains("VALIDATING DIRECTORY STATE", phases);
        Assert.Contains("INDEX READY", phases);
        Assert.DoesNotContain("DISCOVERING FILES", phases);
        Assert.Single(await database.SearchAsync("room", null));
    }

    [Fact]
    public async Task DisconnectedRoot_KeepsIndexedRecords_AndReconnectsWithoutRescanning()
    {
        var rootPath = Path.Combine(_temporaryDirectory, "ReconnectLibrary");
        var audioPath = Path.Combine(rootPath, "Foley", "reconnected.wav");
        TestAudio.WriteSineWave(audioPath, 0.05);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "reconnect-index", "index.db"));
        await database.InitializeAsync();
        LibraryRoot root;
        await using (var firstRun = new LibraryIndexer(database))
        {
            await firstRun.StartAsync();
            root = await firstRun.AddRootAsync(rootPath);
        }

        // Unplugging a drive flags the root and nothing else.
        await database.SetRootAvailabilityAsync(root.Id, false);
        var offline = Assert.Single(await database.SearchAsync("reconnected", null));
        Assert.Equal(FileStatus.Available, offline.Status);
        Assert.False(offline.IsAvailable);
        Assert.True(offline.IsRootOffline);
        Assert.InRange(offline.DurationSeconds, 0.04, 0.06);

        var phases = new List<string>();
        await using (var secondRun = new LibraryIndexer(database))
        {
            secondRun.ProgressChanged += (_, progress) => phases.Add(progress.Phase);
            await secondRun.StartAsync();
        }

        Assert.Contains("INDEX READY", phases);
        Assert.DoesNotContain("DISCOVERING FILES", phases);
        Assert.DoesNotContain("READING METADATA", phases);
        var reconnected = Assert.Single(await database.SearchAsync("reconnected", null));
        Assert.True(reconnected.IsAvailable);
        Assert.Equal(offline.Id, reconnected.Id);
    }

    [Fact]
    public async Task FullScanAfterDirectoryChange_DoesNotReReadUnchangedFiles()
    {
        var rootPath = Path.Combine(_temporaryDirectory, "NoRereadLibrary");
        var keptPath = Path.Combine(rootPath, "kept.wav");
        var removedPath = Path.Combine(rootPath, "removed.wav");
        TestAudio.WriteSineWave(keptPath, 0.05);
        TestAudio.WriteSineWave(removedPath, 0.05);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "noreread-index", "index.db"));
        await database.InitializeAsync();
        LibraryRoot root;
        await using (var firstRun = new LibraryIndexer(database))
        {
            await firstRun.StartAsync();
            root = await firstRun.AddRootAsync(rootPath);
        }

        // A marker that only a re-read of the source could overwrite.
        var kept = Assert.Single(await database.SearchAsync("kept", null));
        await database.UpsertBatchAsync([new AudioMetadata(
            root.Id, kept.Path, kept.FileName, kept.Extension, kept.Directory,
            kept.DurationSeconds, kept.SampleRate, kept.Channels, kept.SizeBytes, kept.LastWriteUtcTicks,
            kept.Keywords, "INDEXED ONCE", kept.MetadataDescription, kept.MetadataKeywords,
            kept.MetadataCategory, kept.MetadataCreator, kept.MetadataComment,
            kept.MetadataSummary, kept.MetadataFormat, FileStatus.Available, null, "marker")]);

        File.Delete(removedPath);
        await using (var secondRun = new LibraryIndexer(database))
            await secondRun.StartAsync();

        var rescanned = Assert.Single(await database.SearchAsync("kept", null));
        Assert.Equal("INDEXED ONCE", rescanned.MetadataTitle);
        Assert.True(rescanned.IsAvailable);
        Assert.Equal(FileStatus.Missing, Assert.Single(await database.SearchAsync("removed", null)).Status);
    }

    [Fact]
    public async Task LibraryStuckOfflineByAnOlderVersion_ReturnsWithoutReimporting()
    {
        var rootPath = Path.Combine(_temporaryDirectory, "LegacyLibrary");
        for (var index = 0; index < 12; index++)
            TestAudio.WriteSineWave(Path.Combine(rootPath, "Pack", $"legacy-{index:00}.wav"), 0.02);
        var databasePath = Path.Combine(_temporaryDirectory, "legacy-index", "index.db");
        var database = new LibraryDatabase(databasePath);
        await database.InitializeAsync();
        await using (var firstRun = new LibraryIndexer(database))
        {
            await firstRun.StartAsync();
            await firstRun.AddRootAsync(rootPath);
        }

        // Exactly what the shipped build left behind: every row marked offline
        // while the root itself reads as available again.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE audio_files SET status = 'missing', last_error = 'Library root is offline';
                UPDATE library_roots SET is_available = 1;
                PRAGMA user_version = 2;
                """;
            await command.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var reopened = new LibraryDatabase(databasePath);
        await reopened.InitializeAsync();
        var phases = new List<string>();
        await using (var secondRun = new LibraryIndexer(reopened))
        {
            secondRun.ProgressChanged += (_, progress) => phases.Add(progress.Phase);
            await secondRun.StartAsync();
        }

        Assert.Contains("INDEX READY", phases);
        Assert.DoesNotContain("READING METADATA", phases);
        var results = await reopened.SearchAsync("legacy", null);
        Assert.Equal(12, results.Count);
        Assert.All(results, result =>
        {
            Assert.True(result.IsAvailable);
            Assert.Null(result.LastError);
            Assert.InRange(result.DurationSeconds, 0.015, 0.025);
        });
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
        return Task.CompletedTask;
    }
}
