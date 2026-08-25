using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace SplitSfx.Tests;

// Read-only inspection of the installed library, for diagnosing the real index:
//   dotnet test --filter "FullyQualifiedName~TempLiveLibraryReport" \
//               --logger "console;verbosity=detailed"
public sealed class TempLiveLibraryReport(ITestOutputHelper output)
{
    [Fact]
    public async Task Report()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "P1Z", "SPLITSFX", "library.db");
        if (!File.Exists(path))
        {
            output.WriteLine("NO LIVE DATABASE");
            return;
        }

        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        foreach (var query in new[]
        {
            "SELECT 'user_version', * FROM pragma_user_version;",
            "SELECT 'roots', id, path, is_available, last_scan_utc_ticks, length(directory_fingerprint) FROM library_roots;",
            "SELECT 'files', COUNT(*), SUM(size_bytes) FROM audio_files;",
            "SELECT 'status', status, COALESCE(last_error, ''), COUNT(*) FROM audio_files GROUP BY status, last_error ORDER BY COUNT(*) DESC LIMIT 8;",
            "SELECT 'metadata_version', metadata_index_version, COUNT(*) FROM audio_files GROUP BY metadata_index_version;",
            "SELECT 'directories', COUNT(DISTINCT directory) FROM audio_files;"
        })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                output.WriteLine(string.Join(" | ", values));
            }
        }
    }
}
