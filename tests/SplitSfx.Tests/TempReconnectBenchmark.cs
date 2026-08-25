using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SplitSfx.Core;
using Xunit.Abstractions;

namespace SplitSfx.Tests;

// Measurement harness for the reconnect path. Kept for re-running by hand:
//   dotnet test --filter "FullyQualifiedName~MeasureReconnectCost" \
//               --logger "console;verbosity=detailed"
public sealed class TempReconnectBenchmark(ITestOutputHelper output) : IDisposable
{
    private readonly string _temporaryDirectory =
        Path.Combine(Path.GetTempPath(), "SplitSfx.Bench", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MeasureReconnectCost()
    {
        const int fileCount = 3000;
        var rootPath = Path.Combine(_temporaryDirectory, "Library");
        for (var index = 0; index < fileCount; index++)
            TestAudio.WriteSineWave(Path.Combine(rootPath, $"pack{index % 20:00}", $"sound-{index:0000}.wav"), 0.02);

        var databasePath = Path.Combine(_temporaryDirectory, "index.db");
        var database = new LibraryDatabase(databasePath);
        await database.InitializeAsync();

        var stopwatch = Stopwatch.StartNew();
        LibraryRoot root;
        await using (var firstRun = new LibraryIndexer(database))
        {
            await firstRun.StartAsync();
            root = await firstRun.AddRootAsync(rootPath);
        }
        output.WriteLine($"FIRST IMPORT ({fileCount} files): {stopwatch.ElapsedMilliseconds} ms");

        // Reconnect on the current model: the root flag flips back and the
        // stored index is reused.
        await database.SetRootAvailabilityAsync(root.Id, false);
        stopwatch.Restart();
        await using (var reconnect = new LibraryIndexer(database))
            await reconnect.StartAsync();
        output.WriteLine($"RECONNECT (new behaviour):  {stopwatch.ElapsedMilliseconds} ms");

        // Worst case that remains: the directory changed, so a full scan runs,
        // but unchanged files are never re-read.
        File.Delete(Path.Combine(rootPath, "pack00", "sound-0000.wav"));
        stopwatch.Restart();
        await using (var rescan = new LibraryIndexer(database))
            await rescan.StartAsync();
        output.WriteLine($"FULL SCAN, no re-reads:     {stopwatch.ElapsedMilliseconds} ms");

        // What the old code did on every single reconnect: re-tag every file.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE audio_files SET metadata_index_version = 0;";
            await command.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
        stopwatch.Restart();
        await using (var reread = new LibraryIndexer(new LibraryDatabase(databasePath)))
            await reread.StartAsync();
        output.WriteLine($"FULL RE-READ (old cost):    {stopwatch.ElapsedMilliseconds} ms");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temporaryDirectory))
            Directory.Delete(_temporaryDirectory, recursive: true);
    }
}
