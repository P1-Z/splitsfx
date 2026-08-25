using System.IO;
using System.Windows;
using System.Windows.Threading;
using SplitSfx.Core;

namespace SplitSfx.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogFatal(args.ExceptionObject as Exception);
        DispatcherUnhandledException += HandleDispatcherException;

        var dataRoot = GetArgumentValue(e.Args, "--data-root=");
        var smokeMarker = GetArgumentValue(e.Args, "--smoke-test=");
        var dragSmokePath = GetArgumentValue(e.Args, "--drag-smoke-path=");
        var audioSmokePath = GetArgumentValue(e.Args, "--audio-smoke-path=");
        var cropSmokePath = GetArgumentValue(e.Args, "--crop-smoke-path=");
        var paths = new AppPaths(dataRoot);
        paths.EnsureCreated();
        var window = new MainWindow(paths);
        if (!string.IsNullOrWhiteSpace(smokeMarker))
        {
            window.Closing += (_, _) => File.AppendAllText(smokeMarker, $"{Environment.NewLine}CLOSING {DateTime.UtcNow:O}");
            window.Closed += (_, _) => File.AppendAllText(smokeMarker, $"{Environment.NewLine}CLOSED {DateTime.UtcNow:O}");
            window.InitializationCompleted += async (_, _) =>
            {
                var layoutResult = await window.RunLayoutSmokeTestAsync();
                var dragResult = string.IsNullOrWhiteSpace(dragSmokePath)
                    ? "FILE DROP NOT REQUESTED"
                    : SplitSfx.App.MainWindow.RunDragPayloadSmokeTest(dragSmokePath);
                var audioResult = string.IsNullOrWhiteSpace(audioSmokePath)
                    ? "PREVIEW NOT REQUESTED"
                    : await window.RunPreviewSmokeTestAsync(audioSmokePath);
                var cropResult = string.IsNullOrWhiteSpace(cropSmokePath)
                    ? "CROP DROP NOT REQUESTED"
                    : await window.RunCropSmokeTestAsync(cropSmokePath);
                File.WriteAllText(smokeMarker,
                    $"READY {DateTime.UtcNow:O}{Environment.NewLine}{layoutResult}{Environment.NewLine}{dragResult}{Environment.NewLine}{audioResult}{Environment.NewLine}{cropResult}");
                _ = window.Dispatcher.BeginInvoke(window.Close);
            };
        }
        MainWindow = window;
        window.Show();
    }

    private static string? GetArgumentValue(IEnumerable<string> arguments, string prefix) => arguments
        .FirstOrDefault(argument => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?
        .Substring(prefix.Length);

    private static void HandleDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        LogFatal(args.Exception);
        MessageBox.Show(args.Exception.Message, "SPLITSFX", MessageBoxButton.OK, MessageBoxImage.Error);
        args.Handled = true;
    }

    private static void LogFatal(Exception? exception)
    {
        if (exception is null)
            return;
        try
        {
            var paths = new AppPaths();
            paths.EnsureCreated();
            File.AppendAllText(Path.Combine(paths.LogsPath, "errors.log"), $"{DateTime.UtcNow:O} {exception}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
