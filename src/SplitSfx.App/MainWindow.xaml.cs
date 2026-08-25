using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SplitSfx.Audio;
using SplitSfx.Core;

namespace SplitSfx.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly CroppedAudioCache _croppedAudio;
    private readonly AudioDragService _dragService;
    private readonly Stopwatch _resultPressTimer = new();
    private Point _resultPressPoint;
    private AudioFileRecord? _pressedResult;
    private Func<Task>? _confirmationAction;
    private bool _closingAfterDispose;
    private bool _closeInProgress;
    private CancellationTokenSource? _cropDragPreparationCancellation;

    public event EventHandler? InitializationCompleted;

    internal async Task<string> RunLayoutSmokeTestAsync()
    {
        var originalSearch = SearchBox.Text;
        SearchBox.Text = "gypqj metal impact";
        var sizes = new[]
        {
            new Size(MinWidth, MinHeight),
            new Size(840, 560),
            new Size(960, 620),
            new Size(1180, 700),
            new Size(1600, 900)
        };
        foreach (var size in sizes)
        {
            Width = size.Width;
            Height = size.Height;
            UpdateLayout();
            var firstCaret = SearchBox.GetRectFromCharacterIndex(0, trailingEdge: false);
            var finalCaret = SearchBox.GetRectFromCharacterIndex(SearchBox.Text.Length, trailingEdge: true);
            if (firstCaret.IsEmpty
                || finalCaret.IsEmpty
                || firstCaret.Top < 0
                || finalCaret.Bottom > SearchBox.ActualHeight
                || SearchPlaceholder.ActualHeight > SearchBox.ActualHeight)
            {
                throw new InvalidOperationException(
                    $"Search glyph or caret bounds were clipped at {size.Width:0}x{size.Height:0}.");
            }
            if (BrowserArea.ActualWidth < 740
                || ResultsList.ActualWidth < 475
                || WaveformView.ActualWidth < 470
                || WaveformView.ActualHeight < 70)
            {
                throw new InvalidOperationException(
                    $"Responsive layout collapsed at {size.Width:0}x{size.Height:0}.");
            }
        }
        SearchBox.Text = originalSearch;
        // Let the normal 70 ms search debounce settle before subsequent
        // playback smoke checks select a result.
        await Task.Delay(180);
        return $"LAYOUT + SEARCH GLYPHS OK {sizes.Length} SIZES";
    }

    internal static string RunDragPayloadSmokeTest(string sourcePath)
    {
        var expected = Path.GetFullPath(sourcePath);
        var data = AudioDragService.CreateDragData(expected, 0, 1, hasSelection: false);
        if (!data.GetDataPresent(DataFormats.FileDrop)
            || data.GetData(DataFormats.FileDrop) is not string[] files
            || files.Length != 1
            || !string.Equals(files[0], expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Full-source drag payload did not contain the original filesystem path.");
        }
        return $"FILE DROP OK {expected}";
    }

    internal Task<string> RunPreviewSmokeTestAsync(string sourcePath) =>
        _viewModel.RunPreviewSmokeTestAsync(sourcePath);

    internal async Task<string> RunCropSmokeTestAsync(string sourcePath)
    {
        var before = Directory.GetFiles(_croppedAudio.DirectoryPath, "*.wav").Length;
        await _viewModel.RunPreviewSmokeTestAsync(sourcePath);
        _viewModel.SetSelection(0.05, 0.20, isFinal: true);
        await _viewModel.TogglePlaybackAsync();
        await Task.Delay(75);
        _viewModel.StopPlayback();
        if (Directory.GetFiles(_croppedAudio.DirectoryPath, "*.wav").Length != before)
            throw new InvalidOperationException("Selection or selection preview created a temporary file before drag.");
        var timer = Stopwatch.StartNew();
        string cropPath;
        using (var first = await _croppedAudio.GetOrCreateAsync(sourcePath, 0.05, 0.20))
        {
            timer.Stop();
            cropPath = first.Path;
            if (first.CacheHit || !File.Exists(first.Path))
                throw new InvalidOperationException("First cropped drag did not create its temporary WAV.");
            var data = AudioDragService.CreateDragData(sourcePath, 0.05, 0.20, true, first.Path);
            if (data.GetData(DataFormats.FileDrop) is not string[] files
                || files.Length != 1
                || !string.Equals(files[0], first.Path, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Cropped drag payload did not contain the generated WAV path.");
            }
        }
        using (var cached = await _croppedAudio.GetOrCreateAsync(sourcePath, 0.05, 0.20))
        {
            if (!cached.CacheHit || !string.Equals(cached.Path, cropPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Repeated cropped drag did not reuse its cached WAV.");
        }
        var after = Directory.GetFiles(_croppedAudio.DirectoryPath, "*.wav").Length;
        if (after != before + 1)
            throw new InvalidOperationException("Cropped drag created an unexpected number of temporary files.");
        await RefreshTempUsageAsync();
        var usage = await _croppedAudio.GetUsageBytesAsync();
        if (!TempUsageText.Text.StartsWith(FormatBytes(usage), StringComparison.Ordinal)
            || !ClearTempButton.IsEnabled)
        {
            throw new InvalidOperationException("Temporary-file usage UI did not reflect the generated crop.");
        }
        var sourceInfo = new FileInfo(sourcePath);
        var sourceLength = sourceInfo.Length;
        var sourceModified = sourceInfo.LastWriteTimeUtc;
        ClearTemp_Click(ClearTempButton, new RoutedEventArgs());
        var confirmationDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (ConfirmationLayer.Visibility != Visibility.Visible && DateTime.UtcNow < confirmationDeadline)
            await Task.Delay(20);
        if (ConfirmationLayer.Visibility != Visibility.Visible
            || !ConfirmationMessage.Text.Contains(FormatBytes(usage), StringComparison.Ordinal)
            || !ConfirmationMessage.Text.Contains("Original audio files will not be affected", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Clear Temp confirmation did not show the actual usage and source-safety warning.");
        }
        var clearAction = _confirmationAction
            ?? throw new InvalidOperationException("Clear Temp confirmation had no explicit action.");
        await clearAction();
        HideConfirmation();
        sourceInfo.Refresh();
        if (await _croppedAudio.GetUsageBytesAsync() != 0
            || sourceInfo.Length != sourceLength
            || sourceInfo.LastWriteTimeUtc != sourceModified)
        {
            throw new InvalidOperationException("Clear Temp did not safely remove only generated crop files.");
        }
        return $"CROP DROP OK {timer.Elapsed.TotalMilliseconds:0.0} MS / NO PRE-DRAG FILE / CACHE HIT / USAGE + CLEAR OK";
    }

    public MainWindow(AppPaths paths)
    {
        InitializeComponent();
        NativeWindow.AttachWorkAreaMaximize(this);
        _croppedAudio = new CroppedAudioCache(paths.TemporaryCropsPath);
        _dragService = new AudioDragService(_croppedAudio);
        _viewModel = new MainViewModel(paths, Dispatcher);
        DataContext = _viewModel;
        Loaded += async (_, _) =>
        {
            try
            {
                await _viewModel.InitializeAsync();
                await RefreshTempUsageAsync();
                SearchBox.Focus();
                InitializationCompleted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                _viewModel.SetStatus($"STARTUP FAILED  {exception.Message}");
                MessageBox.Show(exception.ToString(), "SPLITSFX startup failure", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };
    }

    private async void AddLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Add local sound-effects library",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            await _viewModel.AddRootAsync(dialog.FolderName);
        }
        catch (Exception exception)
        {
            _viewModel.SetStatus($"ADD FAILED  {exception.Message}");
        }
    }

    private void DirectoryTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        _viewModel.SelectedDirectory = e.NewValue as DirectoryNode;
        RemoveRootButton.IsEnabled = _viewModel.SelectedDirectory?.Root is not null;
    }

    private void RemoveRoot_Click(object sender, RoutedEventArgs e)
    {
        var root = _viewModel.SelectedDirectory?.Root;
        if (root is null)
            return;
        ShowConfirmation(
            "REMOVE INDEXED ROOT",
            $"Remove this root and its entries from the SPLITSFX index?\n\n{root.Path}\n\nThe original audio files will not be changed.",
            "REMOVE ROOT",
            _viewModel.RemoveSelectedRootAsync);
    }

    private void ResetLibrary_Click(object sender, RoutedEventArgs e) => ShowConfirmation(
        "RESET LIBRARY",
        "Clear every configured root, indexed entry, stale record, and cached waveform?\n\nThis only removes SPLITSFX's local database/cache state. Original audio files are never deleted or modified.",
        "RESET INDEX",
        _viewModel.ResetLibraryAsync);

    private async void ClearTemp_Click(object sender, RoutedEventArgs e)
    {
        var usage = await _croppedAudio.GetUsageBytesAsync();
        if (usage <= 0)
        {
            await RefreshTempUsageAsync();
            return;
        }
        ShowConfirmation(
            "CLEAR TEMPORARY FILES",
            $"Clear all generated temporary audio files?\n\nThis will delete {FormatBytes(usage)} of generated cropped audio files. Original audio files will not be affected.",
            "CLEAR TEMP",
            ClearTempAsync);
    }

    private async void Play_Click(object sender, RoutedEventArgs e) => await _viewModel.TogglePlaybackAsync();
    private void ClearSelection_Click(object sender, RoutedEventArgs e) => _viewModel.ClearSelection();

    private void WaveformView_SelectionChanged(object? sender, WaveformSelectionChangedEventArgs e) =>
        _viewModel.SetSelection(e.StartSeconds, e.EndSeconds, e.IsFinal);

    private async void WaveformView_ExternalDragRequested(object? sender, EventArgs e)
    {
        if (_viewModel.SelectedFile is not { IsAvailable: true } file || !_viewModel.HasSelection)
            return;
        _cropDragPreparationCancellation?.Cancel();
        _cropDragPreparationCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _cropDragPreparationCancellation = cancellation;
        _viewModel.StopPlayback();
        _viewModel.SetStatus("PREPARING CLIP...");
        try
        {
            var result = await _dragService.BeginDragAsync(
                WaveformView, file, _viewModel.SelectionStart, _viewModel.SelectionEnd, true,
                cancellation.Token);
            _viewModel.SetStatus(result.Message);
        }
        catch (OperationCanceledException)
        {
            _viewModel.SetStatus("DRAG CANCELLED");
        }
        catch (Exception exception)
        {
            _viewModel.SetStatus($"CLIP PREPARATION FAILED  {exception.Message}");
        }
        finally
        {
            if (ReferenceEquals(_cropDragPreparationCancellation, cancellation))
                _cropDragPreparationCancellation = null;
            cancellation.Dispose();
            await RefreshTempUsageAsync();
        }
    }

    private void ResultsList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _resultPressPoint = e.GetPosition(ResultsList);
        _resultPressTimer.Restart();
        _pressedResult = FindAncestor<ListBoxItem>((DependencyObject)e.OriginalSource)?.DataContext as AudioFileRecord;
    }

    private async void ResultsList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pressedResult is not { IsAvailable: true })
            return;
        var point = e.GetPosition(ResultsList);
        var distance = Math.Abs(point.X - _resultPressPoint.X) + Math.Abs(point.Y - _resultPressPoint.Y);
        if (distance < 6 || _resultPressTimer.ElapsedMilliseconds < 100)
            return;
        var file = _pressedResult;
        _pressedResult = null;
        _resultPressTimer.Stop();
        _viewModel.StopPlayback();
        _viewModel.SetStatus("CARRYING FULL SOURCE");
        var result = await _dragService.BeginDragAsync(ResultsList, file, 0, file.DurationSeconds, false);
        _viewModel.SetStatus(result.Message);
    }

    private async void Tags_LostFocus(object sender, RoutedEventArgs e) => await _viewModel.SaveTagsAsync();
    private async void Favorite_Click(object sender, RoutedEventArgs e) => await _viewModel.ToggleFavoriteAsync();

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_cropDragPreparationCancellation is { IsCancellationRequested: false } preparing)
            {
                preparing.Cancel();
                _viewModel.SetStatus("CANCELLING CLIP PREPARATION");
            }
            else if (ConfirmationLayer.Visibility == Visibility.Visible)
                HideConfirmation();
            else
                _viewModel.ClearSelection();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space && Keyboard.FocusedElement is not TextBoxBase)
        {
            if (e.IsRepeat)
            {
                e.Handled = true;
                return;
            }
            await _viewModel.TogglePlaybackAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void ShowConfirmation(string title, string message, string acceptLabel, Func<Task> action)
    {
        _confirmationAction = action;
        ConfirmationTitle.Text = title;
        ConfirmationMessage.Text = message;
        ConfirmationAcceptButton.Content = acceptLabel;
        ConfirmationCancelButton.IsEnabled = true;
        ConfirmationAcceptButton.IsEnabled = true;
        ConfirmationLayer.Visibility = Visibility.Visible;
        ConfirmationCancelButton.Focus();
    }

    private void HideConfirmation()
    {
        ConfirmationLayer.Visibility = Visibility.Collapsed;
        _confirmationAction = null;
    }

    private void ConfirmationCancel_Click(object sender, RoutedEventArgs e) => HideConfirmation();

    private async Task ClearTempAsync()
    {
        _viewModel.SetStatus("CLEARING TEMPORARY FILES");
        var result = await _croppedAudio.ClearAsync();
        await RefreshTempUsageAsync();
        _viewModel.SetStatus(result.SkippedActiveFiles == 0
            ? $"CLEARED {FormatBytes(result.DeletedBytes)} OF TEMPORARY AUDIO"
            : $"CLEARED {FormatBytes(result.DeletedBytes)}  {result.SkippedActiveFiles} ACTIVE FILE(S) RETAINED");
    }

    private async Task RefreshTempUsageAsync()
    {
        try
        {
            var usage = await _croppedAudio.GetUsageBytesAsync();
            TempUsageText.Text = $"{FormatBytes(usage)} / 20 GB";
            ClearTempButton.IsEnabled = usage > 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TempUsageText.Text = "USAGE UNAVAILABLE";
            ClearTempButton.IsEnabled = false;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = Math.Max(0, bytes);
        var unit = 0;
        var display = (double)value;
        while (display >= 1024 && unit < units.Length - 1)
        {
            display /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:N0} {units[unit]}" : $"{display:0.0} {units[unit]}";
    }

    private async void ConfirmationAccept_Click(object sender, RoutedEventArgs e)
    {
        var action = _confirmationAction;
        if (action is null)
            return;
        ConfirmationCancelButton.IsEnabled = false;
        ConfirmationAcceptButton.IsEnabled = false;
        try
        {
            await action();
            HideConfirmation();
        }
        catch (Exception exception)
        {
            HideConfirmation();
            _viewModel.SetStatus($"OPERATION FAILED  {exception.Message}");
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object sender, EventArgs e)
    {
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
        WindowFrame.BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1);
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closingAfterDispose)
            return;
        e.Cancel = true;
        if (_closeInProgress)
            return;
        _closeInProgress = true;
        _cropDragPreparationCancellation?.Cancel();
        IsEnabled = false;
        try
        {
            await _viewModel.DisposeAsync();
            _closingAfterDispose = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
        catch (Exception exception)
        {
            _closeInProgress = false;
            IsEnabled = true;
            _viewModel.SetStatus($"SHUTDOWN FAILED  {exception.Message}");
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
