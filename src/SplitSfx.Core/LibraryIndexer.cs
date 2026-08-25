using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace SplitSfx.Core;

public sealed class LibraryIndexer : IAsyncDisposable
{
    public const int MetadataIndexVersion = 2;
    private const int DiscoveryBatchSize = 256;
    private const int MetadataBatchSize = 256;
    private const int ProgressIntervalMs = 200;
    private static readonly TimeSpan FullValidationInterval = TimeSpan.FromDays(7);
    // Tag parsing is independent per file and dominates the cost of an import,
    // so a chunk is read on several workers instead of one.
    private static readonly int MetadataWorkerCount = Math.Clamp(Environment.ProcessorCount - 1, 2, 8);
    public static readonly IReadOnlySet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".wave", ".mp3", ".flac", ".ogg", ".m4a", ".mp4", ".aac"
    };

    private readonly LibraryDatabase _database;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<long, FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<long, byte> _scansInProgress = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _scanCancellations = new();
    private readonly ConcurrentDictionary<long, Task> _scanTasks = new();
    private readonly ConcurrentDictionary<long, bool> _rootAvailability = new();
    private readonly Channel<FileChange> _changes = Channel.CreateUnbounded<FileChange>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });
    private readonly SemaphoreSlim _scanSlots = new(2, 2);
    private readonly ConcurrentBag<Task> _backgroundTasks = [];
    private IReadOnlyList<LibraryRoot> _roots = [];
    private int _started;

    public LibraryIndexer(LibraryDatabase database) => _database = database;

    public event EventHandler<IndexProgress>? ProgressChanged;
    public event EventHandler? LibraryChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        _roots = await _database.GetRootsAsync(cancellationToken).ConfigureAwait(false);
        _backgroundTasks.Add(Task.Run(() => ProcessChangesAsync(_shutdown.Token), CancellationToken.None));
        _backgroundTasks.Add(Task.Run(() => MonitorRootsAsync(_shutdown.Token), CancellationToken.None));

        var initialScans = new List<Task>(_roots.Count);
        foreach (var root in _roots)
        {
            _rootAvailability[root.Id] = root.IsAvailable;
            if (Directory.Exists(root.Path))
                AttachWatcher(root);
            initialScans.Add(ValidateRootAsync(root, cancellationToken));
        }
        await Task.WhenAll(initialScans).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<LibraryRoot> AddRootAsync(string path, CancellationToken cancellationToken = default)
    {
        var root = await _database.AddRootAsync(path, cancellationToken).ConfigureAwait(false);
        _roots = await _database.GetRootsAsync(cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(root.Path))
            AttachWatcher(root);
        await QueueScan(root).WaitAsync(cancellationToken).ConfigureAwait(false);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return root;
    }

    public async Task<LibraryRoot> AddRootProgressiveAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var root = await _database.AddRootAsync(path, cancellationToken).ConfigureAwait(false);
        _roots = await _database.GetRootsAsync(cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(root.Path))
            AttachWatcher(root);
        _ = QueueScan(root);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return root;
    }

    public async Task RemoveRootAsync(long rootId, CancellationToken cancellationToken = default)
    {
        if (_watchers.TryRemove(rootId, out var watcher))
            watcher.Dispose();
        if (_scanCancellations.TryGetValue(rootId, out var scanCancellation))
            scanCancellation.Cancel();
        if (_scanTasks.TryGetValue(rootId, out var scanTask))
        {
            try
            {
                await scanTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        await _database.RemoveRootAsync(rootId, cancellationToken).ConfigureAwait(false);
        _rootAvailability.TryRemove(rootId, out _);
        _roots = await _database.GetRootsAsync(cancellationToken).ConfigureAwait(false);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task RescanAsync(LibraryRoot root) => QueueScan(root);

    // A root that was only disconnected keeps its entire index. Validation
    // compares the stored directory modification state and escalates to a scan
    // solely when that state actually changed.
    private async Task ValidateRootAsync(LibraryRoot root, CancellationToken cancellationToken)
    {
        if (await RequiresFullScanAsync(root, cancellationToken).ConfigureAwait(false))
        {
            await QueueScan(root).ConfigureAwait(false);
            return;
        }

        if (!root.IsAvailable)
        {
            await _database.SetRootAvailabilityAsync(root.Id, true, cancellationToken).ConfigureAwait(false);
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        _rootAvailability[root.Id] = true;
        var count = await _database.GetFileCountForRootAsync(root.Id, cancellationToken).ConfigureAwait(false);
        ProgressChanged?.Invoke(this, new IndexProgress(
            root.Id, root.Path, count, count, 0, true, null, count, "INDEX READY"));
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        foreach (var cancellation in _scanCancellations.Values)
            cancellation.Cancel();
        var runningScans = _scanTasks.Values.ToArray();
        if (runningScans.Length > 0)
        {
            try
            {
                await Task.WhenAll(runningScans).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        foreach (var watcher in _watchers.Values)
            watcher.Dispose();
        _watchers.Clear();
        _rootAvailability.Clear();
        _roots = [];
        await _database.ClearLibraryAsync(cancellationToken).ConfigureAwait(false);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    private Task QueueScan(LibraryRoot root)
    {
        if (!_scansInProgress.TryAdd(root.Id, 0))
            return _scanTasks.TryGetValue(root.Id, out var running) ? running : Task.CompletedTask;

        var scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        if (!_scanCancellations.TryAdd(root.Id, scanCancellation))
        {
            scanCancellation.Dispose();
            _scansInProgress.TryRemove(root.Id, out _);
            return Task.CompletedTask;
        }
        var task = Task.Run(async () =>
        {
            var acquiredSlot = false;
            try
            {
                await _scanSlots.WaitAsync(scanCancellation.Token).ConfigureAwait(false);
                acquiredSlot = true;
                await ScanRootAsync(root, scanCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (scanCancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                ProgressChanged?.Invoke(this, new IndexProgress(
                    root.Id, root.Path, 0, 0, 1, true, LimitError(exception.Message), 0, "FAILED"));
            }
            finally
            {
                if (acquiredSlot)
                    _scanSlots.Release();
                _scansInProgress.TryRemove(root.Id, out _);
                _scanCancellations.TryRemove(root.Id, out _);
                _scanTasks.TryRemove(root.Id, out _);
                scanCancellation.Dispose();
            }
        }, CancellationToken.None);
        _scanTasks[root.Id] = task;
        _backgroundTasks.Add(task);
        return task;
    }

    private async Task ScanRootAsync(LibraryRoot root, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root.Path))
        {
            // The index of an unplugged drive stays exactly as it is. Only the
            // root carries the offline flag, so reconnecting costs nothing.
            await _database.SetRootAvailabilityAsync(root.Id, false, cancellationToken).ConfigureAwait(false);
            _rootAvailability[root.Id] = false;
            ProgressChanged?.Invoke(this, new IndexProgress(
                root.Id, root.Path, 0, 0, 0, true, null, 0, "ROOT OFFLINE"));
            LibraryChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        await _database.SetRootAvailabilityAsync(root.Id, true, cancellationToken).ConfigureAwait(false);
        _rootAvailability[root.Id] = true;
        var generation = Guid.NewGuid().ToString("N");
        var existing = await _database.GetFileSignaturesAsync(root.Id, cancellationToken).ConfigureAwait(false);
        var files = new List<DiscoveredFile>(existing.Count + Math.Min(existing.Count / 10, 10_000));
        var discoveryBatch = new List<AudioMetadata>(DiscoveryBatchSize);
        var lastReport = Environment.TickCount64;
        foreach (var file in EnumerateAudioFiles(root.Path, cancellationToken))
        {
            files.Add(file);
            if (!existing.ContainsKey(file.Path))
            {
                discoveryBatch.Add(CreateDiscoveredMetadata(root.Id, file, generation));
                if (discoveryBatch.Count >= DiscoveryBatchSize)
                {
                    await _database.UpsertBatchAsync(discoveryBatch, cancellationToken).ConfigureAwait(false);
                    discoveryBatch.Clear();
                    LibraryChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            if (Environment.TickCount64 - lastReport >= ProgressIntervalMs)
            {
                lastReport = Environment.TickCount64;
                ProgressChanged?.Invoke(this, new IndexProgress(
                    root.Id, root.Path, files.Count, 0, 0, false, file.Path,
                    Math.Max(existing.Count, files.Count), "DISCOVERING FILES"));
            }
        }
        if (discoveryBatch.Count > 0)
        {
            await _database.UpsertBatchAsync(discoveryBatch, cancellationToken).ConfigureAwait(false);
            discoveryBatch.Clear();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }

        var metadataBatch = new List<AudioMetadata>(MetadataBatchSize);
        var restoreBatch = new List<string>(MetadataBatchSize);
        var outcomes = new ScanOutcome[MetadataBatchSize];
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = MetadataWorkerCount
        };
        long indexed = 0;
        long errors = 0;
        lastReport = Environment.TickCount64;

        for (var offset = 0; offset < files.Count; offset += MetadataBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = Math.Min(MetadataBatchSize, files.Count - offset);
            Parallel.For(0, chunk, parallelOptions, index =>
            {
                outcomes[index] = ClassifyFile(root.Id, files[offset + index], existing, generation);
            });

            for (var index = 0; index < chunk; index++)
            {
                var outcome = outcomes[index];
                existing.Remove(outcome.Path);
                if (outcome.Metadata is { } metadata)
                {
                    if (metadata.Status == FileStatus.Error)
                        errors++;
                    metadataBatch.Add(metadata);
                }
                else if (outcome.NeedsStatusRestore)
                {
                    restoreBatch.Add(outcome.Path);
                }
            }
            indexed += chunk;
            await FlushScanBatchAsync(metadataBatch, restoreBatch, cancellationToken).ConfigureAwait(false);

            if (Environment.TickCount64 - lastReport >= ProgressIntervalMs)
            {
                lastReport = Environment.TickCount64;
                ProgressChanged?.Invoke(this, new IndexProgress(
                    root.Id, root.Path, files.Count, indexed, errors, false,
                    files[offset + chunk - 1].Path, files.Count, "READING METADATA"));
            }
        }

        await FlushScanBatchAsync(metadataBatch, restoreBatch, cancellationToken).ConfigureAwait(false);

        ProgressChanged?.Invoke(this, new IndexProgress(
            root.Id, root.Path, files.Count, indexed, errors, false, root.Path,
            files.Count, "BUILDING SEARCH INDEX"));
        // A drive pulled mid-scan produces a short enumeration. Deletions are
        // only applied when the root is still there to have been read fully.
        if (!Directory.Exists(root.Path))
        {
            await _database.SetRootAvailabilityAsync(root.Id, false, cancellationToken).ConfigureAwait(false);
            _rootAvailability[root.Id] = false;
            ProgressChanged?.Invoke(this, new IndexProgress(
                root.Id, root.Path, files.Count, indexed, errors, true, null, files.Count, "ROOT OFFLINE"));
            LibraryChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Whatever the completed enumeration did not see is genuinely gone.
        var vanished = existing.Values
            .Where(signature => !string.Equals(signature.Status, FileStatus.Missing, StringComparison.Ordinal))
            .Select(signature => signature.Path)
            .ToArray();
        if (vanished.Length > 0)
            await _database.MarkMissingBatchAsync(vanished, cancellationToken).ConfigureAwait(false);
        var directoryFingerprint = await ComputeDirectoryFingerprintAsync(root, cancellationToken).ConfigureAwait(false);
        await _database.SetRootScanCompletedAsync(root.Id, directoryFingerprint, cancellationToken).ConfigureAwait(false);
        ProgressChanged?.Invoke(this, new IndexProgress(
            root.Id, root.Path, files.Count, indexed, errors, true, null, files.Count, "COMPLETE"));
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<bool> RequiresFullScanAsync(LibraryRoot root, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root.Path))
            return true;
        if (await _database.HasOutdatedMetadataAsync(root.Id, MetadataIndexVersion, cancellationToken).ConfigureAwait(false))
            return true;
        if (root.LastScanUtcTicks <= 0 || string.IsNullOrWhiteSpace(root.DirectoryFingerprint))
            return true;
        var lastScan = new DateTime(root.LastScanUtcTicks, DateTimeKind.Utc);
        if (DateTime.UtcNow - lastScan >= FullValidationInterval)
            return true;

        ProgressChanged?.Invoke(this, new IndexProgress(
            root.Id, root.Path, 0, 0, 0, false, root.Path, null, "VALIDATING DIRECTORY STATE"));
        var currentFingerprint = await ComputeDirectoryFingerprintAsync(root, cancellationToken).ConfigureAwait(false);
        return !string.Equals(currentFingerprint, root.DirectoryFingerprint, StringComparison.Ordinal);
    }

    private async Task<string> ComputeDirectoryFingerprintAsync(LibraryRoot root, CancellationToken cancellationToken)
    {
        var stored = await _database.GetDirectoriesAsync(root.Id, cancellationToken).ConfigureAwait(false);
        var directories = new List<string>(stored.Count + 1) { root.Path };
        directories.AddRange(stored.Where(directory =>
            !string.Equals(directory, root.Path, StringComparison.OrdinalIgnoreCase)));

        // Every entry is an independent directory stat, and on an external or
        // network drive that latency is the whole cost of validation.
        var states = new long[directories.Count];
        Parallel.For(
            0,
            directories.Count,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MetadataWorkerCount },
            index => states[index] = ReadDirectoryState(directories[index]));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var index = 0; index < directories.Count; index++)
            hash.AppendData(Encoding.UTF8.GetBytes($"{directories[index].ToUpperInvariant()}|{states[index]}\n"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static long ReadDirectoryState(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetLastWriteTimeUtc(directory).Ticks : -1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return -2;
        }
    }

    private async Task FlushScanBatchAsync(
        List<AudioMetadata> metadata,
        List<string> restored,
        CancellationToken cancellationToken)
    {
        var changed = metadata.Count > 0 || restored.Count > 0;
        if (metadata.Count > 0)
        {
            await _database.UpsertBatchAsync(metadata, cancellationToken).ConfigureAwait(false);
            metadata.Clear();
        }
        if (restored.Count > 0)
        {
            await _database.MarkAvailableBatchAsync(restored, cancellationToken).ConfigureAwait(false);
            restored.Clear();
        }
        if (changed)
            LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    // A file whose size and modification time still match the stored record is
    // never decoded or re-tagged again, no matter which status the row carries.
    // This is what lets a reconnected drive come back immediately.
    private static ScanOutcome ClassifyFile(
        long rootId,
        DiscoveredFile file,
        IReadOnlyDictionary<string, IndexedFileSignature> existing,
        string generation)
    {
        try
        {
            if (existing.TryGetValue(file.Path, out var signature)
                && signature.SizeBytes == file.SizeBytes
                && signature.LastWriteUtcTicks == file.LastWriteUtcTicks
                && signature.MetadataIndexVersion >= MetadataIndexVersion
                && !signature.HasErrorNote
                && !string.Equals(signature.Status, FileStatus.Error, StringComparison.Ordinal))
            {
                return new ScanOutcome(
                    file.Path, null,
                    !string.Equals(signature.Status, FileStatus.Available, StringComparison.Ordinal));
            }
            return new ScanOutcome(file.Path, ReadMetadata(rootId, file, generation), false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ScanOutcome(file.Path, CreateErrorMetadata(rootId, file, generation, exception), false);
        }
    }

    // Size and modification time come from the directory entry itself, so a
    // scan never pays for a second stat per file.
    private static IEnumerable<DiscoveredFile> EnumerateAudioFiles(string rootPath, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.None
        };
        var pending = new Stack<string>();
        pending.Push(rootPath);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            IEnumerator<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options).GetEnumerator();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            using (entries)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileSystemInfo entry;
                    try
                    {
                        if (!entries.MoveNext())
                            break;
                        entry = entries.Current;
                    }
                    catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
                    {
                        break;
                    }

                    DiscoveredFile discovered;
                    try
                    {
                        if (entry is DirectoryInfo childDirectory)
                        {
                            if ((childDirectory.Attributes & FileAttributes.ReparsePoint) == 0)
                                pending.Push(childDirectory.FullName);
                            continue;
                        }
                        if (entry is not FileInfo file || !SupportedExtensions.Contains(file.Extension))
                            continue;
                        discovered = new DiscoveredFile(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
                    }
                    catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
                    {
                        continue;
                    }
                    yield return discovered;
                }
            }
        }
    }

    private static AudioMetadata ReadMetadata(long rootId, string path, string generation)
    {
        var info = new FileInfo(Path.GetFullPath(path));
        return ReadMetadata(
            rootId,
            new DiscoveredFile(info.FullName, SafeLength(info), SafeLastWriteTicks(info)),
            generation);
    }

    private static AudioMetadata ReadMetadata(long rootId, DiscoveredFile file, string generation)
    {
        var name = Path.GetFileName(file.Path);
        var directory = Path.GetDirectoryName(file.Path) ?? string.Empty;
        var extension = Path.GetExtension(file.Path).ToLowerInvariant();
        try
        {
            using var tagFile = TagLib.File.Create(file.Path, TagLib.ReadStyle.Average);
            var embedded = EmbeddedMetadataReader.Read(tagFile, file.Path);
            return new AudioMetadata(
                rootId, file.Path, name, extension, directory,
                Math.Max(0, tagFile.Properties.Duration.TotalSeconds),
                Math.Max(0, tagFile.Properties.AudioSampleRate),
                Math.Max(0, tagFile.Properties.AudioChannels),
                file.SizeBytes, file.LastWriteUtcTicks, embedded.SearchText,
                embedded.Title, embedded.Description, embedded.Keywords,
                embedded.Category, embedded.Creator, embedded.Comment,
                embedded.Summary, embedded.Format,
                FileStatus.Available, null, generation);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Tag parsing is advisory. Keep the source browsable and let the
            // audio backend make the authoritative decode decision on preview.
            return new AudioMetadata(
                rootId, file.Path, name, extension, directory,
                0, 0, 0, file.SizeBytes, file.LastWriteUtcTicks,
                string.Empty, string.Empty, string.Empty, string.Empty,
                string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
                FileStatus.Available,
                $"Metadata unavailable: {LimitError(exception.Message)}", generation);
        }
    }

    private static AudioMetadata CreateDiscoveredMetadata(long rootId, DiscoveredFile file, string generation) => new(
        rootId, file.Path, Path.GetFileName(file.Path), Path.GetExtension(file.Path).ToLowerInvariant(),
        Path.GetDirectoryName(file.Path) ?? string.Empty,
        0, 0, 0, file.SizeBytes, file.LastWriteUtcTicks,
        string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
        string.Empty, string.Empty, string.Empty, string.Empty,
        FileStatus.Available, null, generation, MetadataIndexVersion: 0);

    private static AudioMetadata CreateErrorMetadata(
        long rootId,
        DiscoveredFile file,
        string generation,
        Exception exception) => new(
        rootId, file.Path, Path.GetFileName(file.Path), Path.GetExtension(file.Path).ToLowerInvariant(),
        Path.GetDirectoryName(file.Path) ?? string.Empty,
        0, 0, 0, file.SizeBytes, file.LastWriteUtcTicks,
        string.Empty, string.Empty, string.Empty, string.Empty,
        string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
        FileStatus.Error, LimitError(exception.Message), generation);

    private static long SafeLength(FileInfo info)
    {
        try { return info.Exists ? info.Length : 0; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static long SafeLastWriteTicks(FileInfo info)
    {
        try { return info.Exists ? info.LastWriteTimeUtc.Ticks : 0; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }

    private void AttachWatcher(LibraryRoot root)
    {
        if (_watchers.ContainsKey(root.Id) || !Directory.Exists(root.Path))
            return;

        var watcher = new FileSystemWatcher(root.Path)
        {
            IncludeSubdirectories = true,
            EnableRaisingEvents = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024
        };
        watcher.Created += (_, args) => HandleWatcherChange(root, args.FullPath, WatcherChangeTypes.Created);
        watcher.Changed += (_, args) => HandleWatcherChange(root, args.FullPath, WatcherChangeTypes.Changed);
        watcher.Deleted += (_, args) => HandleWatcherChange(root, args.FullPath, WatcherChangeTypes.Deleted);
        watcher.Renamed += (_, args) =>
        {
            HandleWatcherChange(root, args.OldFullPath, WatcherChangeTypes.Deleted);
            HandleWatcherChange(root, args.FullPath, WatcherChangeTypes.Created);
        };
        watcher.Error += (_, _) => _ = QueueScan(root);
        watcher.EnableRaisingEvents = true;
        if (!_watchers.TryAdd(root.Id, watcher))
            watcher.Dispose();
    }

    private void HandleWatcherChange(LibraryRoot root, string path, WatcherChangeTypes changeType)
    {
        if (SupportedExtensions.Contains(Path.GetExtension(path)))
        {
            _changes.Writer.TryWrite(new FileChange(root, path, changeType));
            return;
        }

        // Only a new directory can hide unindexed audio. Any other unsupported
        // file appearing in the library is not a reason to rescan the drive.
        if (changeType == WatcherChangeTypes.Created && Directory.Exists(path))
            _ = QueueScan(root);
        else if (changeType == WatcherChangeTypes.Deleted)
            _changes.Writer.TryWrite(new FileChange(root, path, WatcherChangeTypes.Deleted));
    }

    private async Task ProcessChangesAsync(CancellationToken cancellationToken)
    {
        var pending = new Dictionary<string, FileChange>(StringComparer.OrdinalIgnoreCase);
        while (await _changes.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_changes.Reader.TryRead(out var change))
                pending[change.Path] = change;

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            while (_changes.Reader.TryRead(out var change))
                pending[change.Path] = change;

            foreach (var item in pending.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (item.ChangeType == WatcherChangeTypes.Deleted || !File.Exists(item.Path))
                    {
                        // A removed directory raises one event for itself, so
                        // everything indexed underneath it is marked here too.
                        await _database.MarkPathMissingAsync(item.Path, cancellationToken).ConfigureAwait(false);
                        await _database.MarkDirectoryMissingAsync(item.Path, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    if (!SupportedExtensions.Contains(Path.GetExtension(item.Path)))
                        continue;

                    await WaitForStableFileAsync(item.Path, cancellationToken).ConfigureAwait(false);
                    var metadata = ReadMetadata(item.Root.Id, item.Path, "watcher");
                    await _database.UpsertBatchAsync([metadata], cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // One broken or concurrently removed file must not stop the watcher worker.
                }
            }
            pending.Clear();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task MonitorRootsAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (var root in _roots)
            {
                var available = Directory.Exists(root.Path);
                if (available && !_watchers.ContainsKey(root.Id))
                    AttachWatcher(root);
                else if (!available && _watchers.TryRemove(root.Id, out var watcher))
                    watcher.Dispose();

                var previous = _rootAvailability.GetOrAdd(root.Id, root.IsAvailable);
                if (previous == available)
                    continue;

                // Disconnecting only flips the root flag; every indexed file
                // record survives untouched.
                _rootAvailability[root.Id] = available;
                await _database.SetRootAvailabilityAsync(root.Id, available, cancellationToken).ConfigureAwait(false);
                LibraryChanged?.Invoke(this, EventArgs.Empty);
                if (!available)
                    continue;

                // A returning drive revalidates exactly like startup does, so it
                // reuses the stored index unless the directories really changed.
                var current = await _database.GetRootAsync(root.Id, cancellationToken).ConfigureAwait(false);
                if (current is not null)
                    _backgroundTasks.Add(ValidateReconnectedRootAsync(current, cancellationToken));
            }
        }
    }

    private static async Task WaitForStableFileAsync(string path, CancellationToken cancellationToken)
    {
        long previousLength = -1;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                var length = new FileInfo(path).Length;
                if (length == previousLength)
                    return;
                previousLength = length;
            }
            catch (IOException)
            {
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string LimitError(string message) => message.Length <= 500 ? message : message[..500];

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        foreach (var watcher in _watchers.Values)
            watcher.Dispose();
        _watchers.Clear();
        _changes.Writer.TryComplete();
        try
        {
            await Task.WhenAll(_backgroundTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _shutdown.Dispose();
        _scanSlots.Dispose();
    }

    private async Task ValidateReconnectedRootAsync(LibraryRoot root, CancellationToken cancellationToken)
    {
        try
        {
            await ValidateRootAsync(root, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ProgressChanged?.Invoke(this, new IndexProgress(
                root.Id, root.Path, 0, 0, 1, true, LimitError(exception.Message), 0, "FAILED"));
        }
    }

    private sealed record FileChange(LibraryRoot Root, string Path, WatcherChangeTypes ChangeType);

    private readonly record struct DiscoveredFile(string Path, long SizeBytes, long LastWriteUtcTicks);

    private readonly record struct ScanOutcome(string Path, AudioMetadata? Metadata, bool NeedsStatusRestore);
}
