using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace SplitSfx.Core;

public sealed partial class LibraryDatabase
{
    private readonly string _connectionString;

    public LibraryDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (directory is not null)
            Directory.CreateDirectory(directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, "PRAGMA synchronous=NORMAL;", cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, "PRAGMA temp_store=MEMORY;", cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, SchemaSql, cancellationToken).ConfigureAwait(false);
        await EnsureColumnAsync(
            connection, "library_roots", "last_scan_utc_ticks",
            "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
        await EnsureColumnAsync(
            connection, "library_roots", "directory_fingerprint",
            "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        foreach (var column in MetadataColumns)
        {
            await EnsureColumnAsync(
                connection, "audio_files", column,
                "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        }
        await EnsureColumnAsync(
            connection, "audio_files", "metadata_index_version",
            "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);

        var schemaVersion = await GetUserVersionAsync(connection, cancellationToken).ConfigureAwait(false);
        var searchColumns = await GetSearchColumnCountAsync(connection, cancellationToken).ConfigureAwait(false);
        if (schemaVersion < 2 || searchColumns != 10)
            await MigrateSearchIndexV2Async(connection, cancellationToken).ConfigureAwait(false);
        if (schemaVersion < 3)
            await MigrateOfflineStateV3Async(connection, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LibraryRoot> AddRootAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeRootPath(path);
        var available = Directory.Exists(normalized);
        var now = DateTime.UtcNow;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO library_roots(path, added_utc_ticks, is_available)
                VALUES(@path, @added, @available)
                ON CONFLICT(path) DO UPDATE SET is_available = excluded.is_available;
                """;
            command.Parameters.AddWithValue("@path", normalized);
            command.Parameters.AddWithValue("@added", now.Ticks);
            command.Parameters.AddWithValue("@available", available ? 1 : 0);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT id, path, is_available, added_utc_ticks, last_scan_utc_ticks, directory_fingerprint
            FROM library_roots WHERE path = @path COLLATE NOCASE;
            """;
        query.Parameters.AddWithValue("@path", normalized);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The library root could not be persisted.");
        return ReadRoot(reader);
    }

    public async Task<IReadOnlyList<LibraryRoot>> GetRootsAsync(CancellationToken cancellationToken = default)
    {
        var roots = new List<LibraryRoot>();
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, path, is_available, added_utc_ticks, last_scan_utc_ticks, directory_fingerprint
            FROM library_roots ORDER BY path COLLATE NOCASE;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            roots.Add(ReadRoot(reader));
        return roots;
    }

    public async Task<LibraryRoot?> GetRootAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, path, is_available, added_utc_ticks, last_scan_utc_ticks, directory_fingerprint
            FROM library_roots WHERE id = @id;
            """;
        command.Parameters.AddWithValue("@id", rootId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRoot(reader) : null;
    }

    public async Task RemoveRootAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM library_roots WHERE id = @id;";
        command.Parameters.AddWithValue("@id", rootId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearLibraryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM library_roots;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await ExecuteNonQueryAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, IndexedFileSignature>> GetFileSignaturesAsync(
        long rootId,
        CancellationToken cancellationToken = default)
    {
        var signatures = new Dictionary<string, IndexedFileSignature>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT path, size_bytes, last_write_utc_ticks, status, metadata_index_version,
                   last_error IS NOT NULL
            FROM audio_files WHERE root_id = @root;
            """;
        command.Parameters.AddWithValue("@root", rootId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var signature = new IndexedFileSignature(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt64(5) != 0);
            signatures[signature.Path] = signature;
        }
        return signatures;
    }

    public Task MarkAvailableBatchAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        UpdateStatusBatchAsync(paths, FileStatus.Available, null, cancellationToken);

    public Task MarkMissingBatchAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        UpdateStatusBatchAsync(paths, FileStatus.Missing, "File not found during completed scan", cancellationToken);

    private async Task UpdateStatusBatchAsync(
        IReadOnlyList<string> paths,
        string status,
        string? error,
        CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
            return;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE audio_files
            SET status = @status,
                last_error = @error,
                indexed_utc_ticks = @indexed
            WHERE path = @path COLLATE NOCASE;
            """;
        command.Parameters.Add("@status", SqliteType.Text).Value = status;
        command.Parameters.Add("@error", SqliteType.Text).Value = (object?)error ?? DBNull.Value;
        command.Parameters.Add("@indexed", SqliteType.Integer).Value = DateTime.UtcNow.Ticks;
        var pathParameter = command.Parameters.Add("@path", SqliteType.Text);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pathParameter.Value = path;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkFileErrorAsync(long id, string error, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE audio_files SET status = 'error', last_error = @error WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@error", error.Length <= 500 ? error : error[..500]);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetRootAvailabilityAsync(long rootId, bool available, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE library_roots SET is_available = @available WHERE id = @id;";
        command.Parameters.AddWithValue("@available", available ? 1 : 0);
        command.Parameters.AddWithValue("@id", rootId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetRootScanCompletedAsync(
        long rootId,
        string directoryFingerprint,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE library_roots
            SET last_scan_utc_ticks = @completed,
                directory_fingerprint = @fingerprint,
                is_available = 1
            WHERE id = @id;
            """;
        command.Parameters.AddWithValue("@completed", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("@fingerprint", directoryFingerprint);
        command.Parameters.AddWithValue("@id", rootId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> GetFileCountForRootAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM audio_files WHERE root_id = @root;";
        command.Parameters.AddWithValue("@root", rootId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<bool> HasOutdatedMetadataAsync(
        long rootId,
        int requiredVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM audio_files WHERE root_id = @root AND metadata_index_version < @version LIMIT 1);";
        command.Parameters.AddWithValue("@root", rootId);
        command.Parameters.AddWithValue("@version", requiredVersion);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    public async Task UpsertBatchAsync(IReadOnlyList<AudioMetadata> items, CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
            return;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO audio_files(
                root_id, path, file_name, extension, directory, duration_seconds,
                sample_rate, channels, size_bytes, last_write_utc_ticks, keywords,
                metadata_title, metadata_description, metadata_keywords, metadata_category,
                metadata_creator, metadata_comment, metadata_summary, metadata_format,
                metadata_index_version, status, last_error, scan_generation, indexed_utc_ticks)
            VALUES(
                @root, @path, @name, @extension, @directory, @duration,
                @rate, @channels, @size, @modified, @keywords,
                @metadataTitle, @metadataDescription, @metadataKeywords, @metadataCategory,
                @metadataCreator, @metadataComment, @metadataSummary, @metadataFormat,
                @metadataVersion, @status, @error, @generation, @indexed)
            ON CONFLICT(path) DO UPDATE SET
                root_id = excluded.root_id,
                file_name = excluded.file_name,
                extension = excluded.extension,
                directory = excluded.directory,
                duration_seconds = excluded.duration_seconds,
                sample_rate = excluded.sample_rate,
                channels = excluded.channels,
                size_bytes = excluded.size_bytes,
                last_write_utc_ticks = excluded.last_write_utc_ticks,
                keywords = excluded.keywords,
                metadata_title = excluded.metadata_title,
                metadata_description = excluded.metadata_description,
                metadata_keywords = excluded.metadata_keywords,
                metadata_category = excluded.metadata_category,
                metadata_creator = excluded.metadata_creator,
                metadata_comment = excluded.metadata_comment,
                metadata_summary = excluded.metadata_summary,
                metadata_format = excluded.metadata_format,
                metadata_index_version = excluded.metadata_index_version,
                status = excluded.status,
                last_error = excluded.last_error,
                scan_generation = excluded.scan_generation,
                indexed_utc_ticks = excluded.indexed_utc_ticks,
                waveform_cache_key = CASE
                    WHEN audio_files.last_write_utc_ticks = excluded.last_write_utc_ticks
                         AND audio_files.size_bytes = excluded.size_bytes
                    THEN audio_files.waveform_cache_key ELSE NULL END;
            """;
        var root = command.Parameters.Add("@root", SqliteType.Integer);
        var path = command.Parameters.Add("@path", SqliteType.Text);
        var name = command.Parameters.Add("@name", SqliteType.Text);
        var extension = command.Parameters.Add("@extension", SqliteType.Text);
        var directory = command.Parameters.Add("@directory", SqliteType.Text);
        var duration = command.Parameters.Add("@duration", SqliteType.Real);
        var rate = command.Parameters.Add("@rate", SqliteType.Integer);
        var channels = command.Parameters.Add("@channels", SqliteType.Integer);
        var size = command.Parameters.Add("@size", SqliteType.Integer);
        var modified = command.Parameters.Add("@modified", SqliteType.Integer);
        var keywords = command.Parameters.Add("@keywords", SqliteType.Text);
        var metadataTitle = command.Parameters.Add("@metadataTitle", SqliteType.Text);
        var metadataDescription = command.Parameters.Add("@metadataDescription", SqliteType.Text);
        var metadataKeywords = command.Parameters.Add("@metadataKeywords", SqliteType.Text);
        var metadataCategory = command.Parameters.Add("@metadataCategory", SqliteType.Text);
        var metadataCreator = command.Parameters.Add("@metadataCreator", SqliteType.Text);
        var metadataComment = command.Parameters.Add("@metadataComment", SqliteType.Text);
        var metadataSummary = command.Parameters.Add("@metadataSummary", SqliteType.Text);
        var metadataFormat = command.Parameters.Add("@metadataFormat", SqliteType.Text);
        var metadataVersion = command.Parameters.Add("@metadataVersion", SqliteType.Integer);
        var status = command.Parameters.Add("@status", SqliteType.Text);
        var error = command.Parameters.Add("@error", SqliteType.Text);
        var generation = command.Parameters.Add("@generation", SqliteType.Text);
        var indexed = command.Parameters.Add("@indexed", SqliteType.Integer);

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            root.Value = item.RootId;
            path.Value = item.Path;
            name.Value = item.FileName;
            extension.Value = item.Extension;
            directory.Value = item.Directory;
            duration.Value = item.DurationSeconds;
            rate.Value = item.SampleRate;
            channels.Value = item.Channels;
            size.Value = item.SizeBytes;
            modified.Value = item.LastWriteUtcTicks;
            keywords.Value = item.Keywords;
            metadataTitle.Value = item.MetadataTitle;
            metadataDescription.Value = item.MetadataDescription;
            metadataKeywords.Value = item.MetadataKeywords;
            metadataCategory.Value = item.MetadataCategory;
            metadataCreator.Value = item.MetadataCreator;
            metadataComment.Value = item.MetadataComment;
            metadataSummary.Value = item.MetadataSummary;
            metadataFormat.Value = item.MetadataFormat;
            metadataVersion.Value = item.MetadataIndexVersion;
            status.Value = item.Status;
            error.Value = (object?)item.LastError ?? DBNull.Value;
            generation.Value = item.ScanGeneration;
            indexed.Value = DateTime.UtcNow.Ticks;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkPathMissingAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE audio_files SET status = 'missing', last_error = 'File not found' WHERE path = @path COLLATE NOCASE;";
        command.Parameters.AddWithValue("@path", Path.GetFullPath(path));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkDirectoryMissingAsync(string directory, CancellationToken cancellationToken = default)
    {
        var prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE audio_files
            SET status = 'missing', last_error = 'Containing folder was removed'
            WHERE status <> 'missing'
              AND (directory = @directory COLLATE NOCASE OR directory LIKE @directoryLike ESCAPE '\');
            """;
        command.Parameters.AddWithValue("@directory", prefix);
        command.Parameters.AddWithValue("@directoryLike", EscapeLike(prefix + Path.DirectorySeparatorChar) + "%");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AudioFileRecord>> SearchAsync(
        string? query,
        string? directoryPrefix,
        int limit = 1000,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 5000);
        var fts = BuildFtsQuery(query);
        var results = new List<AudioFileRecord>(Math.Min(limit, 512));

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var hasSearch = fts.Length > 0;
        command.CommandText = hasSearch
            ? """
                SELECT f.id, f.root_id, f.path, f.file_name, f.extension, f.directory,
                       f.duration_seconds, f.sample_rate, f.channels, f.size_bytes,
                       f.last_write_utc_ticks, f.tags, f.keywords,
                       f.metadata_title, f.metadata_description, f.metadata_keywords,
                       f.metadata_category, f.metadata_creator, f.metadata_comment,
                       f.metadata_summary, f.metadata_format, f.favorite,
                       f.waveform_cache_key, f.status, f.last_error, r.is_available
                FROM audio_search s
                JOIN audio_files f ON f.id = s.rowid
                JOIN library_roots r ON r.id = f.root_id
                WHERE audio_search MATCH @query
                  AND (@directory = '' OR f.directory = @directory COLLATE NOCASE OR f.directory LIKE @directoryLike ESCAPE '\')
                ORDER BY f.status <> 'available' OR r.is_available = 0, f.favorite DESC,
                         bm25(audio_search, 8.0, 2.5, 5.0, 6.0, 5.5, 6.0, 4.5, 2.0, 3.5, 1.0),
                         f.file_name COLLATE NOCASE
                LIMIT @limit;
                """
            : """
                SELECT f.id, f.root_id, f.path, f.file_name, f.extension, f.directory,
                       f.duration_seconds, f.sample_rate, f.channels, f.size_bytes,
                       f.last_write_utc_ticks, f.tags, f.keywords,
                       f.metadata_title, f.metadata_description, f.metadata_keywords,
                       f.metadata_category, f.metadata_creator, f.metadata_comment,
                       f.metadata_summary, f.metadata_format, f.favorite,
                       f.waveform_cache_key, f.status, f.last_error, r.is_available
                FROM audio_files f
                JOIN library_roots r ON r.id = f.root_id
                WHERE (@directory = '' OR f.directory = @directory COLLATE NOCASE OR f.directory LIKE @directoryLike ESCAPE '\')
                ORDER BY f.status <> 'available' OR r.is_available = 0, f.favorite DESC,
                         f.file_name COLLATE NOCASE
                LIMIT @limit;
                """;
        command.Parameters.AddWithValue("@query", fts);
        var directory = directoryPrefix is null ? string.Empty : Path.GetFullPath(directoryPrefix).TrimEnd(Path.DirectorySeparatorChar);
        command.Parameters.AddWithValue("@directory", directory);
        command.Parameters.AddWithValue("@directoryLike", EscapeLike(directory + Path.DirectorySeparatorChar) + "%");
        command.Parameters.AddWithValue("@limit", limit);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(ReadAudioFile(reader));
        return results;
    }

    public async Task<IReadOnlyList<string>> GetDirectoriesAsync(long rootId, CancellationToken cancellationToken = default)
    {
        var directories = new List<string>();
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT directory FROM audio_files WHERE root_id = @root ORDER BY directory COLLATE NOCASE;";
        command.Parameters.AddWithValue("@root", rootId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            directories.Add(reader.GetString(0));
        return directories;
    }

    public async Task SetTagsAsync(long id, string tags, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE audio_files SET tags = @tags WHERE id = @id;";
        command.Parameters.AddWithValue("@tags", tags.Trim());
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetFavoriteAsync(long id, bool favorite, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE audio_files SET favorite = @favorite WHERE id = @id;";
        command.Parameters.AddWithValue("@favorite", favorite ? 1 : 0);
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetWaveformCacheKeyAsync(long id, string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE audio_files SET waveform_cache_key = @key WHERE id = @id;";
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<LibraryStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                SUM(CASE WHEN f.status = 'available' AND r.is_available <> 0 THEN 1 ELSE 0 END),
                SUM(CASE WHEN f.status = 'missing' OR (f.status = 'available' AND r.is_available = 0) THEN 1 ELSE 0 END),
                SUM(CASE WHEN f.status = 'error' THEN 1 ELSE 0 END)
            FROM audio_files f
            JOIN library_roots r ON r.id = f.root_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new LibraryStats(
            reader.IsDBNull(0) ? 0 : reader.GetInt64(0),
            reader.IsDBNull(1) ? 0 : reader.GetInt64(1),
            reader.IsDBNull(2) ? 0 : reader.GetInt64(2));
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        var exists = false;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA table_info({table});";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }
        if (!exists)
            await ExecuteNonQueryAsync(connection, $"ALTER TABLE {table} ADD COLUMN {column} {definition};", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> GetUserVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task<int> GetSearchColumnCountAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(audio_search);";
        var count = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            count++;
        return count;
    }

    private static async Task MigrateSearchIndexV2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SearchIndexV2Sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Earlier versions rewrote every file row to 'missing' whenever a drive was
    // unplugged, which forced a complete re-import on the next connect. Root
    // availability is now the only offline state, so those rows are restored
    // once and never rewritten again.
    private static async Task MigrateOfflineStateV3Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE audio_files
            SET status = 'available', last_error = NULL
            WHERE status = 'missing' AND last_error = 'Library root is offline';

            PRAGMA user_version = 3;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static LibraryRoot ReadRoot(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetInt64(2) != 0,
        new DateTime(reader.GetInt64(3), DateTimeKind.Utc),
        reader.GetInt64(4),
        reader.GetString(5));

    private static AudioFileRecord ReadAudioFile(SqliteDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
        reader.GetString(4), reader.GetString(5), reader.GetDouble(6), reader.GetInt32(7),
        reader.GetInt32(8), reader.GetInt64(9), reader.GetInt64(10), reader.GetString(11),
        reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetString(15),
        reader.GetString(16), reader.GetString(17), reader.GetString(18), reader.GetString(19),
        reader.GetString(20), reader.GetInt64(21) != 0,
        reader.IsDBNull(22) ? null : reader.GetString(22), reader.GetString(23),
        reader.IsDBNull(24) ? null : reader.GetString(24),
        reader.GetInt64(25) != 0);

    private static string NormalizeRootPath(string path)
    {
        var fullPath = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(fullPath);
        return string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string BuildFtsQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return string.Empty;

        var tokens = SearchTokenRegex().Matches(query)
            .Select(match => match.Value)
            .Where(value => value.Length > 0)
            .Take(16)
            .Select(value => $"\"{value.Replace("\"", "\"\"")}\"*");
        return string.Join(" AND ", tokens);
    }

    private static string EscapeLike(string input) => input.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    [GeneratedRegex("[\\p{L}\\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex SearchTokenRegex();

    private static readonly string[] MetadataColumns =
    [
        "metadata_title", "metadata_description", "metadata_keywords", "metadata_category",
        "metadata_creator", "metadata_comment", "metadata_summary", "metadata_format"
    ];

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS library_roots(
            id INTEGER PRIMARY KEY,
            path TEXT NOT NULL COLLATE NOCASE UNIQUE,
            added_utc_ticks INTEGER NOT NULL,
            is_available INTEGER NOT NULL DEFAULT 1,
            last_scan_utc_ticks INTEGER NOT NULL DEFAULT 0,
            directory_fingerprint TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS audio_files(
            id INTEGER PRIMARY KEY,
            root_id INTEGER NOT NULL REFERENCES library_roots(id) ON DELETE CASCADE,
            path TEXT NOT NULL COLLATE NOCASE UNIQUE,
            file_name TEXT NOT NULL,
            extension TEXT NOT NULL,
            directory TEXT NOT NULL COLLATE NOCASE,
            duration_seconds REAL NOT NULL DEFAULT 0,
            sample_rate INTEGER NOT NULL DEFAULT 0,
            channels INTEGER NOT NULL DEFAULT 0,
            size_bytes INTEGER NOT NULL DEFAULT 0,
            last_write_utc_ticks INTEGER NOT NULL DEFAULT 0,
            tags TEXT NOT NULL DEFAULT '',
            keywords TEXT NOT NULL DEFAULT '',
            metadata_title TEXT NOT NULL DEFAULT '',
            metadata_description TEXT NOT NULL DEFAULT '',
            metadata_keywords TEXT NOT NULL DEFAULT '',
            metadata_category TEXT NOT NULL DEFAULT '',
            metadata_creator TEXT NOT NULL DEFAULT '',
            metadata_comment TEXT NOT NULL DEFAULT '',
            metadata_summary TEXT NOT NULL DEFAULT '',
            metadata_format TEXT NOT NULL DEFAULT '',
            metadata_index_version INTEGER NOT NULL DEFAULT 0,
            favorite INTEGER NOT NULL DEFAULT 0,
            waveform_cache_key TEXT NULL,
            status TEXT NOT NULL DEFAULT 'available',
            last_error TEXT NULL,
            scan_generation TEXT NOT NULL DEFAULT '',
            indexed_utc_ticks INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS ix_audio_files_root_directory ON audio_files(root_id, directory);
        CREATE INDEX IF NOT EXISTS ix_audio_files_status ON audio_files(status);
        CREATE INDEX IF NOT EXISTS ix_audio_files_modified ON audio_files(last_write_utc_ticks);

        CREATE VIRTUAL TABLE IF NOT EXISTS audio_search USING fts5(
            file_name, directory, tags, keywords,
            content='audio_files', content_rowid='id',
            tokenize='unicode61 remove_diacritics 2'
        );

        CREATE TRIGGER IF NOT EXISTS audio_files_ai AFTER INSERT ON audio_files BEGIN
            INSERT INTO audio_search(rowid, file_name, directory, tags, keywords)
            VALUES (new.id, new.file_name, new.directory, new.tags, new.keywords);
        END;
        CREATE TRIGGER IF NOT EXISTS audio_files_ad AFTER DELETE ON audio_files BEGIN
            INSERT INTO audio_search(audio_search, rowid, file_name, directory, tags, keywords)
            VALUES ('delete', old.id, old.file_name, old.directory, old.tags, old.keywords);
        END;
        CREATE TRIGGER IF NOT EXISTS audio_files_au AFTER UPDATE OF file_name, directory, tags, keywords ON audio_files BEGIN
            INSERT INTO audio_search(audio_search, rowid, file_name, directory, tags, keywords)
            VALUES ('delete', old.id, old.file_name, old.directory, old.tags, old.keywords);
            INSERT INTO audio_search(rowid, file_name, directory, tags, keywords)
            VALUES (new.id, new.file_name, new.directory, new.tags, new.keywords);
        END;
        """;

    private const string SearchIndexV2Sql = """
        DROP TRIGGER IF EXISTS audio_files_ai;
        DROP TRIGGER IF EXISTS audio_files_ad;
        DROP TRIGGER IF EXISTS audio_files_au;
        DROP TABLE IF EXISTS audio_search;

        CREATE VIRTUAL TABLE audio_search USING fts5(
            file_name, directory, tags, metadata_title, metadata_description,
            metadata_keywords, metadata_category, metadata_creator, metadata_comment, keywords,
            content='audio_files', content_rowid='id',
            tokenize='unicode61 remove_diacritics 2'
        );

        INSERT INTO audio_search(
            rowid, file_name, directory, tags, metadata_title, metadata_description,
            metadata_keywords, metadata_category, metadata_creator, metadata_comment, keywords)
        SELECT id, file_name, directory, tags, metadata_title, metadata_description,
               metadata_keywords, metadata_category, metadata_creator, metadata_comment, keywords
        FROM audio_files;

        CREATE TRIGGER audio_files_ai AFTER INSERT ON audio_files BEGIN
            INSERT INTO audio_search(
                rowid, file_name, directory, tags, metadata_title, metadata_description,
                metadata_keywords, metadata_category, metadata_creator, metadata_comment, keywords)
            VALUES (
                new.id, new.file_name, new.directory, new.tags, new.metadata_title, new.metadata_description,
                new.metadata_keywords, new.metadata_category, new.metadata_creator, new.metadata_comment, new.keywords);
        END;
        CREATE TRIGGER audio_files_ad AFTER DELETE ON audio_files BEGIN
            INSERT INTO audio_search(
                audio_search, rowid, file_name, directory, tags, metadata_title, metadata_description,
                metadata_keywords, metadata_category, metadata_creator, metadata_comment, keywords)
            VALUES (
                'delete', old.id, old.file_name, old.directory, old.tags, old.metadata_title, old.metadata_description,
                old.metadata_keywords, old.metadata_category, old.metadata_creator, old.metadata_comment, old.keywords);
        END;
        CREATE TRIGGER audio_files_au AFTER UPDATE OF
            file_name, directory, tags, metadata_title, metadata_description, metadata_keywords,
            metadata_category, metadata_creator, metadata_comment, keywords ON audio_files BEGIN
            INSERT INTO audio_search(
                audio_search, rowid, file_name, directory, tags, metadata_title, metadata_description,
                metadata_keywords, metadata_category, metadata_creator, metadata_comment, keywords)
            VALUES (
                'delete', old.id, old.file_name, old.directory, old.tags, old.metadata_title, old.metadata_description,
                old.metadata_keywords, old.metadata_category, old.metadata_creator, old.metadata_comment, old.keywords);
            INSERT INTO audio_search(
                rowid, file_name, directory, tags, metadata_title, metadata_description,
                metadata_keywords, metadata_category, metadata_creator, metadata_comment, keywords)
            VALUES (
                new.id, new.file_name, new.directory, new.tags, new.metadata_title, new.metadata_description,
                new.metadata_keywords, new.metadata_category, new.metadata_creator, new.metadata_comment, new.keywords);
        END;

        PRAGMA user_version = 2;
        """;
}
