using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using SplitSfx.Audio;
using SplitSfx.Core;

namespace SplitSfx.App;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly LibraryDatabase _database;
    private readonly LibraryIndexer _indexer;
    private readonly AudioPlaybackService _playback;
    private readonly WaveformCache _waveforms;
    private readonly System.Windows.Threading.Dispatcher _dispatcher;
    private readonly Dictionary<long, IndexProgress> _indexProgress = [];
    private readonly HashSet<long> _activeScanRoots = [];
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _waveformCancellation;
    private CancellationTokenSource? _playbackRequestCancellation;
    private Task _waveformLoadTask = Task.CompletedTask;
    private string _searchText = string.Empty;
    private DirectoryNode? _selectedDirectory;
    private AudioFileRecord? _selectedFile;
    private WaveformData? _waveform;
    private double _selectionStart;
    private double _selectionEnd;
    private double _playbackPosition = double.NaN;
    private AudioPlaybackState _playbackState;
    private string _statusText = "INITIALIZING";
    private string _waveformStatus = "SELECT A SOUND";
    private string _tagsText = string.Empty;
    private bool _hasRoots;
    private bool _isLibraryBusy = true;
    private string _busyTitle = "LOADING LIBRARY";
    private string _loadingPhase = "OPENING LOCAL INDEX";
    private string _loadingCountText = "PREPARING";
    private string _loadingCurrentPath = string.Empty;
    private double _loadingPercent;
    private bool _loadingIsIndeterminate = true;
    private bool _isScanning;
    private bool _hasDeterminateScanProgress;
    private bool _startupValidationRunning;
    private Task _startupIndexingTask = Task.CompletedTask;
    private int _refreshQueued;
    private long _searchVersion;
    private long _directoryVersion;
    private LibraryStats? _libraryStats;
    private long _playbackRequestId;
    private bool _disposed;
    private bool _directoryRefreshInProgress;
    private bool _resultsRefreshInProgress;
    private DateTime _lastDirectoryRefreshUtc = DateTime.MinValue;

    public MainViewModel(AppPaths paths, System.Windows.Threading.Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _database = new LibraryDatabase(paths.DatabasePath);
        _indexer = new LibraryIndexer(_database);
        _playback = new AudioPlaybackService();
        _waveforms = new WaveformCache(paths.WaveformCachePath);

        _indexer.ProgressChanged += HandleIndexProgress;
        _indexer.LibraryChanged += HandleLibraryChanged;
        _playback.PositionChanged += HandlePlaybackPosition;
        _playback.PlaybackEnded += HandlePlaybackEnded;
    }

    public ObservableCollection<DirectoryNode> DirectoryRoots { get; } = [];
    public BulkObservableCollection<AudioFileRecord> Results { get; } = [];

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                QueueSearch();
        }
    }

    public DirectoryNode? SelectedDirectory
    {
        get => _selectedDirectory;
        set
        {
            if (_directoryRefreshInProgress && value is null && _selectedDirectory is not null)
                return;
            if (SetProperty(ref _selectedDirectory, value))
                QueueSearch(immediate: true);
        }
    }

    public AudioFileRecord? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (_resultsRefreshInProgress && value is null && _selectedFile is not null)
                return;
            if (_selectedFile is { } current && value is not null && current.Id == value.Id)
            {
                var previousTags = current.Tags;
                if (!SetProperty(ref _selectedFile, value))
                    return;
                if (string.Equals(TagsText, previousTags, StringComparison.Ordinal))
                    TagsText = value.Tags;
                NotifySelectedFileProperties();
                return;
            }

            if (!SetProperty(ref _selectedFile, value))
                return;
            TagsText = value?.Tags ?? string.Empty;
            ClearSelection(stopPlayback: true);
            NotifySelectedFileProperties();
            _waveformLoadTask = LoadAndPreviewSelectedAsync(value);
        }
    }

    public WaveformData? Waveform
    {
        get => _waveform;
        private set => SetProperty(ref _waveform, value);
    }

    public double SelectionStart
    {
        get => _selectionStart;
        private set
        {
            if (SetProperty(ref _selectionStart, value))
            {
                OnPropertyChanged(nameof(SelectionStartText));
                OnPropertyChanged(nameof(SelectionDurationText));
                OnPropertyChanged(nameof(HasSelection));
            }
        }
    }

    public double SelectionEnd
    {
        get => _selectionEnd;
        private set
        {
            if (SetProperty(ref _selectionEnd, value))
            {
                OnPropertyChanged(nameof(SelectionEndText));
                OnPropertyChanged(nameof(SelectionDurationText));
                OnPropertyChanged(nameof(HasSelection));
            }
        }
    }

    public bool HasSelection => SelectionEnd - SelectionStart > 0.00001;
    public string SelectionStartText => TimeFormatting.Format(SelectionStart);
    public string SelectionEndText => TimeFormatting.Format(SelectionEnd);
    public string SelectionDurationText => TimeFormatting.Format(Math.Max(0, SelectionEnd - SelectionStart));

    public double PlaybackPosition
    {
        get => _playbackPosition;
        private set => SetProperty(ref _playbackPosition, value);
    }

    public AudioPlaybackState PlaybackState
    {
        get => _playbackState;
        private set
        {
            if (SetProperty(ref _playbackState, value))
            {
                OnPropertyChanged(nameof(IsPlaying));
                OnPropertyChanged(nameof(IsPaused));
                OnPropertyChanged(nameof(PlayLabel));
            }
        }
    }

    public bool IsPlaying => PlaybackState == AudioPlaybackState.Playing;
    public bool IsPaused => PlaybackState == AudioPlaybackState.Paused;
    public string PlayLabel => PlaybackState switch
    {
        AudioPlaybackState.Loading => "CANCEL",
        AudioPlaybackState.Playing => "PAUSE",
        AudioPlaybackState.Paused => "RESUME",
        _ => "PLAY"
    };

    public bool HasSelectedFile => SelectedFile is not null;
    public bool HasRoots { get => _hasRoots; private set => SetProperty(ref _hasRoots, value); }
    public bool IsLibraryBusy
    {
        get => _isLibraryBusy;
        private set
        {
            if (SetProperty(ref _isLibraryBusy, value))
                OnPropertyChanged(nameof(IsMainInteractive));
        }
    }
    public bool IsMainInteractive => !IsLibraryBusy;
    public string BusyTitle { get => _busyTitle; private set => SetProperty(ref _busyTitle, value); }
    public string LoadingPhase { get => _loadingPhase; private set => SetProperty(ref _loadingPhase, value); }
    public string LoadingCountText { get => _loadingCountText; private set => SetProperty(ref _loadingCountText, value); }
    public string LoadingCurrentPath { get => _loadingCurrentPath; private set => SetProperty(ref _loadingCurrentPath, value); }
    public double LoadingPercent { get => _loadingPercent; private set => SetProperty(ref _loadingPercent, value); }
    public bool LoadingIsIndeterminate { get => _loadingIsIndeterminate; private set => SetProperty(ref _loadingIsIndeterminate, value); }
    public bool IsScanning { get => _isScanning; private set => SetProperty(ref _isScanning, value); }
    public bool HasDeterminateScanProgress { get => _hasDeterminateScanProgress; private set => SetProperty(ref _hasDeterminateScanProgress, value); }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string WaveformStatus { get => _waveformStatus; private set => SetProperty(ref _waveformStatus, value); }
    public string TagsText { get => _tagsText; set => SetProperty(ref _tagsText, value); }
    public string SelectedPath => SelectedFile?.Path ?? string.Empty;
    public string SelectedTechnicalDetails => SelectedFile is null
        ? string.Empty
        : $"{SelectedFile.ExtensionLabel}  {SelectedFile.SampleRate:N0} Hz  {SelectedFile.Channels} ch  {SelectedFile.DurationText}";
    public string SelectedMetadataSummary => SelectedFile?.MetadataSummary ?? string.Empty;

    public async Task InitializeAsync()
    {
        BeginBusy("OPENING LIBRARY", "LOADING LOCAL INDEX");
        // Device creation is the only expensive one-time playback operation.
        // Start it alongside SQLite/UI hydration, then keep its clock alive so
        // the first click does not pay the driver startup penalty.
        var audioWarmup = WarmAudioEngineAsync();
        await Task.Run(() => _database.InitializeAsync());
        await RefreshRootsAsync().ConfigureAwait(true);
        await SearchNowAsync().ConfigureAwait(true);
        if (!audioWarmup.IsCompleted)
        {
            LoadingPhase = "STARTING AUDIO OUTPUT";
            LoadingCountText = "PREPARING INSTANT PREVIEW";
        }
        await audioWarmup.ConfigureAwait(true);
        EndBusy();
        StatusText = HasRoots ? "INDEX LOADED  VALIDATING IN BACKGROUND" : "ADD A LIBRARY TO BEGIN";

        if (HasRoots)
        {
            _startupValidationRunning = true;
            UpdateScanningState();
            _startupIndexingTask = RunStartupIndexingAsync();
        }
        else
        {
            await _indexer.StartAsync().ConfigureAwait(true);
        }
    }

    private async Task RunStartupIndexingAsync()
    {
        try
        {
            await _indexer.StartAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            StatusText = $"INDEX VALIDATION FAILED  {SingleLine(exception.Message)}";
        }
        finally
        {
            _startupValidationRunning = false;
            UpdateScanningState();
        }
    }

    private async Task WarmAudioEngineAsync()
    {
        try
        {
            await _playback.WarmUpAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            StatusText = $"AUDIO DEVICE UNAVAILABLE  {SingleLine(exception.Message)}";
        }
    }

    public async Task AddRootAsync(string path)
    {
        LoadingPhase = "DISCOVERING FILES";
        LoadingCountText = "STARTING SCAN";
        LoadingCurrentPath = path;
        LoadingPercent = 0;
        LoadingIsIndeterminate = true;
        HasDeterminateScanProgress = false;
        IsScanning = true;
        try
        {
            var root = await _indexer.AddRootProgressiveAsync(path).ConfigureAwait(true);
            _activeScanRoots.Add(root.Id);
            await RefreshRootsAsync().ConfigureAwait(true);
            await SearchNowAsync().ConfigureAwait(true);
            StatusText = "SCANNING LIBRARY IN BACKGROUND";
        }
        catch
        {
            IsScanning = false;
            throw;
        }
    }

    public async Task RemoveSelectedRootAsync()
    {
        var root = SelectedDirectory?.Root;
        if (root is null)
            return;
        BeginBusy("UPDATING LIBRARY", "REMOVING INDEXED ROOT");
        try
        {
            StopPlayback();
            SelectedFile = null;
            await _indexer.RemoveRootAsync(root.Id).ConfigureAwait(true);
            SelectedDirectory = null;
            await RefreshRootsAsync().ConfigureAwait(true);
            await SearchNowAsync().ConfigureAwait(true);
        }
        finally
        {
            EndBusy();
        }
    }

    public async Task ResetLibraryAsync()
    {
        BeginBusy("RESETTING LIBRARY", "CLEARING LOCAL INDEX");
        try
        {
            StopPlayback();
            _waveformCancellation?.Cancel();
            try { await _waveformLoadTask.ConfigureAwait(true); }
            catch (OperationCanceledException) { }
            SelectedFile = null;
            SelectedDirectory = null;
            Waveform = null;
            await _indexer.ResetAsync().ConfigureAwait(true);
            LoadingPhase = "CLEARING WAVEFORM CACHE";
            await _waveforms.ClearAsync().ConfigureAwait(true);
            DirectoryRoots.Clear();
            Results.Clear();
            SearchText = string.Empty;
            HasRoots = false;
            _activeScanRoots.Clear();
            _startupValidationRunning = false;
            IsScanning = false;
            HasDeterminateScanProgress = false;
            WaveformStatus = "SELECT A SOUND";
            StatusText = "LIBRARY RESET COMPLETE";
        }
        finally
        {
            EndBusy();
        }
    }

    public async Task TogglePlaybackAsync()
    {
        switch (PlaybackState)
        {
            case AudioPlaybackState.Loading:
                StopPlayback();
                return;
            case AudioPlaybackState.Playing:
                if (_playback.Pause())
                {
                    PlaybackState = AudioPlaybackState.Paused;
                    StatusText = HasSelection ? "SELECTION PAUSED" : "PREVIEW PAUSED";
                }
                return;
            case AudioPlaybackState.Paused:
                if (_playback.Resume())
                {
                    PlaybackState = AudioPlaybackState.Playing;
                    StatusText = HasSelection ? $"PLAYING SELECTION  {SelectionDurationText}" : "PLAYING FULL SOURCE";
                }
                return;
            default:
                await StartPlaybackAsync(SelectedFile).ConfigureAwait(true);
                return;
        }
    }

    public void StopPlayback()
    {
        Interlocked.Increment(ref _playbackRequestId);
        _playbackRequestCancellation?.Cancel();
        _playback.Stop();
        PlaybackState = AudioPlaybackState.Stopped;
        PlaybackPosition = double.NaN;
        if (SelectedFile is not null)
            StatusText = "READY";
    }

    public void SetSelection(double start, double end, bool isFinal)
    {
        if (PlaybackState != AudioPlaybackState.Stopped)
            StopPlayback();
        var duration = Waveform?.DurationSeconds ?? SelectedFile?.DurationSeconds ?? 0;
        SelectionStart = Math.Clamp(Math.Min(start, end), 0, duration);
        SelectionEnd = Math.Clamp(Math.Max(start, end), 0, duration);
        if (SelectionEnd - SelectionStart <= 0.00001 && isFinal)
            ClearSelection(stopPlayback: false);
        StatusText = HasSelection ? $"SELECTION  {SelectionDurationText}" : "READY";
    }

    public void ClearSelection(bool stopPlayback = true)
    {
        if (stopPlayback && PlaybackState != AudioPlaybackState.Stopped)
            StopPlayback();
        SelectionStart = 0;
        SelectionEnd = 0;
        PlaybackPosition = double.NaN;
        OnPropertyChanged(nameof(HasSelection));
    }

    public async Task SaveTagsAsync()
    {
        if (SelectedFile is null || string.Equals(SelectedFile.Tags, TagsText.Trim(), StringComparison.Ordinal))
            return;
        await _database.SetTagsAsync(SelectedFile.Id, TagsText).ConfigureAwait(true);
        StatusText = "TAGS SAVED";
        QueueSearch(immediate: true);
    }

    public async Task ToggleFavoriteAsync()
    {
        if (SelectedFile is null)
            return;
        await _database.SetFavoriteAsync(SelectedFile.Id, !SelectedFile.IsFavorite).ConfigureAwait(true);
        StatusText = SelectedFile.IsFavorite ? "FAVORITE REMOVED" : "FAVORITE ADDED";
        QueueSearch(immediate: true);
    }

    public void SetStatus(string status) => StatusText = status;

    internal async Task<string> RunPreviewSmokeTestAsync(string sourcePath)
    {
        var expected = Path.GetFullPath(sourcePath);
        var file = (await _database.SearchAsync(Path.GetFileNameWithoutExtension(expected), null, 5000)
                .ConfigureAwait(true))
            .FirstOrDefault(item => string.Equals(item.Path, expected, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Audio smoke-test source is not present in the index.");
        var started = new TaskCompletionSource<PlaybackStartedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<PlaybackEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<PlaybackStartedEventArgs>? startedHandler = (_, args) =>
        {
            if (string.Equals(args.SourcePath, expected, StringComparison.OrdinalIgnoreCase))
                started.TrySetResult(args);
        };
        EventHandler<PlaybackEndedEventArgs>? endedHandler = (_, args) =>
        {
            if (string.Equals(args.SourcePath, expected, StringComparison.OrdinalIgnoreCase))
                ended.TrySetResult(args);
        };
        _playback.PlaybackStarted += startedHandler;
        _playback.PlaybackEnded += endedHandler;
        try
        {
            if (SelectedFile?.Id == file.Id)
                _waveformLoadTask = LoadAndPreviewSelectedAsync(file);
            else
                SelectedFile = file;
            var playback = await started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(true);
            await _waveformLoadTask.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(true);
            if (Waveform is null || Waveform.PeakCount == 0)
                throw new InvalidOperationException("Preview started but its waveform was not generated.");
            var completion = await ended.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(true);
            if (completion.Error is not null)
                throw new InvalidOperationException("Preview ended with an audio error.", completion.Error);
            return $"PREVIEW OK {playback.PreparationTime.TotalMilliseconds:0.0} MS / {Waveform.PeakCount:N0} PEAKS";
        }
        finally
        {
            _playback.PlaybackStarted -= startedHandler;
            _playback.PlaybackEnded -= endedHandler;
            StopPlayback();
        }
    }

    private async Task LoadAndPreviewSelectedAsync(AudioFileRecord? file)
    {
        _waveformCancellation?.Cancel();
        _waveformCancellation?.Dispose();
        _waveformCancellation = new CancellationTokenSource();
        var token = _waveformCancellation.Token;
        Waveform = null;
        if (file is null)
        {
            WaveformStatus = "SELECT A SOUND";
            return;
        }
        if (!file.IsAvailable || !File.Exists(file.Path))
        {
            WaveformStatus = file.Status == FileStatus.Error ? "SOURCE ERROR" : "SOURCE OFFLINE";
            StatusText = file.LastError is { Length: > 0 }
                ? $"PREVIEW UNAVAILABLE  {SingleLine(file.LastError)}"
                : "SOURCE OFFLINE  RECONNECT THE LIBRARY DRIVE";
            return;
        }

        // Commit the first preview buffer before any uncached waveform job is
        // allowed to start reading the same source (especially important on HDDs).
        var playbackStart = StartPlaybackAsync(file);
        WaveformStatus = "BUILDING WAVEFORM...";
        try
        {
            await playbackStart.ConfigureAwait(true);
            if (token.IsCancellationRequested || SelectedFile?.Id != file.Id)
                return;
            var result = await _waveforms.GetOrCreateAsync(
                file.Path, file.SizeBytes, file.LastWriteUtcTicks, token,
                file.DurationSeconds).ConfigureAwait(true);
            if (token.IsCancellationRequested || SelectedFile?.Id != file.Id)
                return;
            Waveform = result.Data;
            WaveformStatus = string.Empty;
            await _database.SetWaveformCacheKeyAsync(file.Id, result.Key, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
            {
                WaveformStatus = "WAVEFORM UNAVAILABLE";
                StatusText = $"WAVEFORM FAILED  {SingleLine(exception.Message)}";
            }
        }
    }

    private async Task StartPlaybackAsync(AudioFileRecord? file)
    {
        if (file is null)
            return;
        if (!file.IsAvailable || !File.Exists(file.Path))
        {
            PlaybackState = AudioPlaybackState.Stopped;
            StatusText = "SOURCE OFFLINE OR UNREADABLE";
            return;
        }

        _playbackRequestCancellation?.Cancel();
        _playbackRequestCancellation?.Dispose();
        _playbackRequestCancellation = new CancellationTokenSource();
        var token = _playbackRequestCancellation.Token;
        var requestId = Interlocked.Increment(ref _playbackRequestId);
        var duration = Waveform?.DurationSeconds ?? file.DurationSeconds;
        var start = HasSelection ? SelectionStart : 0;
        var end = HasSelection ? SelectionEnd : duration > 0 ? duration : double.MaxValue;
        PlaybackState = AudioPlaybackState.Loading;
        StatusText = "OPENING PREVIEW";

        try
        {
            var started = await _playback.PlayAsync(file.Path, start, end, token).ConfigureAwait(true);
            if (!started || token.IsCancellationRequested || requestId != _playbackRequestId || SelectedFile?.Id != file.Id)
                return;
            PlaybackPosition = start;
            PlaybackState = AudioPlaybackState.Playing;
            StatusText = HasSelection ? $"PLAYING SELECTION  {SelectionDurationText}" : "PLAYING FULL SOURCE";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (requestId != _playbackRequestId)
                return;
            PlaybackState = AudioPlaybackState.Stopped;
            PlaybackPosition = double.NaN;
            StatusText = $"PREVIEW FAILED  {SingleLine(exception.Message)}";
            if (ShouldMarkSourceError(exception))
                await MarkSourceErrorAsync(file, exception).ConfigureAwait(true);
        }
    }

    private void QueueSearch(bool immediate = false)
    {
        if (IsLibraryBusy)
            return;
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        var token = _searchCancellation.Token;
        _ = RunSearchAfterDelayAsync(immediate ? TimeSpan.Zero : TimeSpan.FromMilliseconds(70), token);
    }

    private async Task RunSearchAfterDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(true);
            await SearchNowAsync(cancellationToken, refreshStats: false).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SearchNowAsync(CancellationToken cancellationToken = default, bool refreshStats = true)
    {
        if (refreshStats)
            _libraryStats = null;
        var cachedStats = _libraryStats;
        var version = ++_searchVersion;
        var query = SearchText;
        var directory = SelectedDirectory?.FullPath;
        // Microsoft.Data.Sqlite runs reads synchronously, including its async APIs.
        var (results, stats) = await Task.Run(async () =>
        {
            var matches = await _database.SearchAsync(query, directory, limit: 5000, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var counts = cachedStats ?? await _database.GetStatsAsync(cancellationToken);
            return (matches, counts);
        }, cancellationToken);
        if (_disposed || cancellationToken.IsCancellationRequested || version != _searchVersion
            || query != SearchText || directory != SelectedDirectory?.FullPath)
            return;
        _libraryStats = stats;
        var selectedId = SelectedFile?.Id;
        AudioFileRecord? restoredSelection = selectedId is null
            ? null
            : results.FirstOrDefault(result => result.Id == selectedId);
        if (!Results.SequenceEqual(results))
        {
            _resultsRefreshInProgress = true;
            try
            {
                Results.ReplaceAll(results);
                if (restoredSelection is not null)
                    RestoreSelectedFileWithoutPreview(restoredSelection);
            }
            finally
            {
                _resultsRefreshInProgress = false;
            }
        }
        if (selectedId is not null && restoredSelection is null)
            SelectedFile = null;
        StatusText = $"{results.Count:N0} SHOWN  {stats.AvailableFiles:N0} AVAILABLE  {stats.MissingFiles:N0} OFFLINE  {stats.ErrorFiles:N0} ERRORS";
    }

    private async Task RefreshRootsAsync(CancellationToken cancellationToken = default)
    {
        var version = ++_directoryVersion;
        var nodes = await Task.Run(async () =>
        {
            var roots = await _database.GetRootsAsync(cancellationToken);
            var tree = new List<DirectoryNode>(roots.Count);
            foreach (var root in roots)
            {
                var rootNode = new DirectoryNode
                {
                    DisplayName = new DirectoryInfo(root.Path).Name,
                    FullPath = root.Path,
                    RootId = root.Id,
                    Root = root
                };
                var directories = await _database.GetDirectoriesAsync(root.Id, cancellationToken);
                BuildDirectoryTree(rootNode, directories);
                tree.Add(rootNode);
            }
            return tree;
        }, cancellationToken);
        if (_disposed || version != _directoryVersion)
            return;
        if (!DirectoryTreesEquivalent(DirectoryRoots, nodes))
        {
            var selectedPath = _selectedDirectory?.FullPath;
            _directoryRefreshInProgress = true;
            try
            {
                DirectoryRoots.Clear();
                foreach (var node in nodes)
                    DirectoryRoots.Add(node);
                var restoredDirectory = FindDirectoryByPath(nodes, selectedPath);
                if (!ReferenceEquals(_selectedDirectory, restoredDirectory))
                {
                    _selectedDirectory = restoredDirectory;
                    OnPropertyChanged(nameof(SelectedDirectory));
                }
            }
            finally
            {
                _directoryRefreshInProgress = false;
            }
            if (selectedPath is not null && _selectedDirectory is null)
                QueueSearch(immediate: true);
        }
        HasRoots = DirectoryRoots.Count > 0;
        _lastDirectoryRefreshUtc = DateTime.UtcNow;
    }

    private void RestoreSelectedFileWithoutPreview(AudioFileRecord value)
    {
        var previousTags = _selectedFile?.Tags;
        _selectedFile = value;
        OnPropertyChanged(nameof(SelectedFile));
        if (previousTags is null || string.Equals(TagsText, previousTags, StringComparison.Ordinal))
            TagsText = value.Tags;
        NotifySelectedFileProperties();
    }

    private static DirectoryNode? FindDirectoryByPath(IEnumerable<DirectoryNode> nodes, string? path)
    {
        if (path is null)
            return null;
        foreach (var node in nodes)
        {
            if (string.Equals(node.FullPath, path, StringComparison.OrdinalIgnoreCase))
                return node;
            var child = FindDirectoryByPath(node.Children, path);
            if (child is not null)
                return child;
        }
        return null;
    }

    private static bool DirectoryTreesEquivalent(
        IReadOnlyList<DirectoryNode> current,
        IReadOnlyList<DirectoryNode> replacement)
    {
        if (current.Count != replacement.Count)
            return false;
        for (var index = 0; index < current.Count; index++)
        {
            var left = current[index];
            var right = replacement[index];
            if (left.RootId != right.RootId
                || !string.Equals(left.FullPath, right.FullPath, StringComparison.OrdinalIgnoreCase)
                || left.Root?.IsAvailable != right.Root?.IsAvailable
                || !DirectoryTreesEquivalent(left.Children, right.Children))
            {
                return false;
            }
        }
        return true;
    }

    private static void BuildDirectoryTree(DirectoryNode rootNode, IReadOnlyList<string> directories)
    {
        // Folders are looked up by path instead of by scanning each child list,
        // which keeps the build linear in the number of folders.
        var index = new Dictionary<string, DirectoryNode>(directories.Count, StringComparer.OrdinalIgnoreCase)
        {
            [rootNode.FullPath] = rootNode
        };
        foreach (var directory in directories)
        {
            if (!directory.StartsWith(rootNode.FullPath, StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = Path.GetRelativePath(rootNode.FullPath, directory);
            if (relative == ".")
                continue;
            var current = rootNode;
            var currentPath = rootNode.FullPath;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (part.Length == 0)
                    continue;
                currentPath = Path.Combine(currentPath, part);
                if (!index.TryGetValue(currentPath, out var child))
                {
                    child = new DirectoryNode { DisplayName = part, FullPath = currentPath, RootId = rootNode.RootId };
                    var insertAt = 0;
                    while (insertAt < current.Children.Count
                        && string.Compare(current.Children[insertAt].DisplayName, part, StringComparison.OrdinalIgnoreCase) < 0)
                        insertAt++;
                    current.Children.Insert(insertAt, child);
                    index[currentPath] = child;
                }
                current = child;
            }
        }
    }

    private void BeginBusy(string title, string phase)
    {
        ++_searchVersion;
        ++_directoryVersion;
        _indexProgress.Clear();
        BusyTitle = title;
        LoadingPhase = phase;
        LoadingCountText = "PREPARING";
        LoadingCurrentPath = string.Empty;
        LoadingPercent = 0;
        LoadingIsIndeterminate = true;
        IsLibraryBusy = true;
    }

    private void EndBusy()
    {
        LoadingIsIndeterminate = false;
        LoadingPercent = 100;
        IsLibraryBusy = false;
    }

    private void HandleIndexProgress(object? sender, IndexProgress progress) => _dispatcher.BeginInvoke(() =>
    {
        _indexProgress[progress.RootId] = progress;
        if (progress.IsComplete)
            _activeScanRoots.Remove(progress.RootId);
        else
            _activeScanRoots.Add(progress.RootId);
        UpdateScanningState();
        LoadingPhase = progress.Phase;
        LoadingCurrentPath = progress.CurrentPath ?? progress.RootPath;
        var total = _indexProgress.Values.Sum(item => item.Total ?? 0);
        var processed = _indexProgress.Values.Sum(item =>
            item.Phase == "DISCOVERING FILES" ? item.Discovered : item.Indexed);
        var isDiscovering = _indexProgress.Values.Any(item =>
            !item.IsComplete && item.Phase == "DISCOVERING FILES");
        LoadingIsIndeterminate = isDiscovering || total <= 0;
        HasDeterminateScanProgress = IsScanning && !isDiscovering && total > 0;
        LoadingPercent = total <= 0 ? 0 : Math.Clamp(processed * 100d / total, 0, 100);
        LoadingCountText = isDiscovering
            ? $"{_indexProgress.Values.Sum(item => item.Discovered):N0} FILES FOUND"
            : total <= 0 ? $"{processed:N0} FILES" : $"{processed:N0} / {total:N0}  {LoadingPercent:0}%";
        StatusText = progress.IsComplete
            ? $"INDEX COMPLETE  {progress.Indexed:N0} FILES  {progress.Errors:N0} ERRORS"
            : $"{progress.Phase}  {progress.Indexed:N0} READY  {progress.Errors:N0} ERRORS";
    });

    private void UpdateScanningState()
    {
        IsScanning = _startupValidationRunning || _activeScanRoots.Count > 0;
        if (!IsScanning)
            HasDeterminateScanProgress = false;
    }

    private void HandleLibraryChanged(object? sender, EventArgs args)
    {
        if (IsLibraryBusy || Interlocked.Exchange(ref _refreshQueued, 1) != 0)
            return;
        _dispatcher.BeginInvoke(async () =>
        {
            try
            {
                // A running scan reports constantly. Refreshing the browser on
                // every batch costs far more than the newly indexed rows are
                // worth, so the live view coalesces while scanning.
                await Task.Delay(IsScanning ? 1500 : 350).ConfigureAwait(true);
                if (IsLibraryBusy)
                    return;
                await SearchNowAsync().ConfigureAwait(true);
                var directoryInterval = IsScanning ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(5);
                if (DateTime.UtcNow - _lastDirectoryRefreshUtc >= directoryInterval)
                    await RefreshRootsAsync().ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                StatusText = $"REFRESH FAILED  {SingleLine(exception.Message)}";
            }
            finally
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
            }
        });
    }

    private void HandlePlaybackPosition(object? sender, PlaybackPositionEventArgs args) =>
        _dispatcher.BeginInvoke(() => PlaybackPosition = args.PositionSeconds);

    private void HandlePlaybackEnded(object? sender, PlaybackEndedEventArgs args) => _dispatcher.BeginInvoke(async () =>
    {
        if (args.SourcePath is null
            || !string.Equals(args.SourcePath, SelectedFile?.Path, StringComparison.OrdinalIgnoreCase))
            return;
        PlaybackState = AudioPlaybackState.Stopped;
        PlaybackPosition = double.NaN;
        if (args.Error is null)
        {
            StatusText = "READY";
            return;
        }

        StatusText = $"PREVIEW FAILED  {SingleLine(args.Error.Message)}";
        if (SelectedFile is { } file)
            await MarkSourceErrorAsync(file, args.Error).ConfigureAwait(true);
    });

    private async Task MarkSourceErrorAsync(AudioFileRecord file, Exception exception)
    {
        await _database.MarkFileErrorAsync(file.Id, SingleLine(exception.Message)).ConfigureAwait(true);
        WaveformStatus = "SOURCE ERROR";
        await SearchNowAsync().ConfigureAwait(true);
    }

    private void NotifySelectedFileProperties()
    {
        OnPropertyChanged(nameof(HasSelectedFile));
        OnPropertyChanged(nameof(SelectedPath));
        OnPropertyChanged(nameof(SelectedTechnicalDetails));
        OnPropertyChanged(nameof(SelectedMetadataSummary));
    }

    private static bool ShouldMarkSourceError(Exception exception) =>
        exception is InvalidDataException or NotSupportedException or FileNotFoundException or IOException;

    private static string SingleLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _searchCancellation?.Cancel();
        _waveformCancellation?.Cancel();
        _playbackRequestCancellation?.Cancel();
        _playback.Dispose();
        await _indexer.DisposeAsync().ConfigureAwait(false);
        try { await _startupIndexingTask.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _searchCancellation?.Dispose();
        _waveformCancellation?.Dispose();
        _playbackRequestCancellation?.Dispose();
    }
}
