using Microsoft.Data.Sqlite;
using SplitSfx.Core;

namespace SplitSfx.Tests;

public sealed class LibraryResetTests : IAsyncLifetime
{
    private readonly string _temporaryDirectory = Path.Combine(Path.GetTempPath(), "SplitSfx.Tests", Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Reset_ClearsInternalIndex_ButPreservesSourceAudio()
    {
        var sourcePath = Path.Combine(_temporaryDirectory, "Library", "source.wav");
        TestAudio.WriteSineWave(sourcePath, 0.25);
        var database = new LibraryDatabase(Path.Combine(_temporaryDirectory, "index", "library.db"));
        await database.InitializeAsync();
        await using var indexer = new LibraryIndexer(database);
        await indexer.StartAsync();
        await indexer.AddRootAsync(Path.GetDirectoryName(sourcePath)!);
        Assert.Single(await database.SearchAsync(string.Empty, null));

        await indexer.ResetAsync();

        Assert.True(File.Exists(sourcePath));
        Assert.Empty(await database.GetRootsAsync());
        Assert.Empty(await database.SearchAsync(string.Empty, null));
        Assert.Equal(new LibraryStats(0, 0, 0), await database.GetStatsAsync());
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
        return Task.CompletedTask;
    }
}
