using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SplitSfx.App;

internal static class NativeWindow
{
    private const uint GaRoot = 2;
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 2;
    private const int SwMinimize = 6;

    public static void AttachWorkAreaMaximize(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            HwndSource.FromHwnd(handle)?.AddHook(WorkAreaWindowProcedure);
        };
    }

    public static IDisposable MinimizeWhenDragStarts(UIElement source)
    {
        var window = Window.GetWindow(source);
        if (window is null)
            return EmptyDisposable.Instance;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return EmptyDisposable.Instance;
        return new DragMinimizeRegistration(source, handle);
    }

    public static bool IsVegasAtCursor()
    {
        if (!GetCursorPos(out var point))
            return false;
        var window = GetAncestor(WindowFromPoint(point), GaRoot);
        if (window == IntPtr.Zero)
            return false;
        GetWindowThreadProcessId(window, out var processId);
        if (processId == 0)
            return false;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName.StartsWith("vegas", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static IntPtr WorkAreaWindowProcedure(
        IntPtr window,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message != WmGetMinMaxInfo || lParam == IntPtr.Zero)
            return IntPtr.Zero;

        var monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
            return IntPtr.Zero;
        var info = GetMonitorInfo(monitor);
        var minMax = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        minMax.MaxPosition.X = info.WorkArea.Left - info.MonitorArea.Left;
        minMax.MaxPosition.Y = info.WorkArea.Top - info.MonitorArea.Top;
        minMax.MaxSize.X = info.WorkArea.Width;
        minMax.MaxSize.Y = info.WorkArea.Height;
        Marshal.StructureToPtr(minMax, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    private static MonitorInfo GetMonitorInfo(IntPtr monitor)
    {
        var native = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref native))
            throw new InvalidOperationException("Windows did not provide monitor work-area information.");
        return new MonitorInfo(native.Monitor, native.Work, native.Flags);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref NativeMonitorInfo info);

    private sealed class DragMinimizeRegistration : IDisposable
    {
        private readonly UIElement _source;
        private readonly IntPtr _window;
        private int _minimizeRequested;

        public DragMinimizeRegistration(UIElement source, IntPtr window)
        {
            _source = source;
            _window = window;
            _source.GiveFeedback += HandleGiveFeedback;
        }

        private void HandleGiveFeedback(object sender, GiveFeedbackEventArgs args)
        {
            if (Interlocked.Exchange(ref _minimizeRequested, 1) != 0)
                return;
            // GiveFeedback is raised only after OLE has entered its native drag
            // loop. Posting the minimize at this point hides SPLITSFX without
            // destroying the source mouse gesture or taking focus back later.
            ShowWindowAsync(_window, SwMinimize);
        }

        public void Dispose() => _source.GiveFeedback -= HandleGiveFeedback;
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static EmptyDisposable Instance { get; } = new();
        public void Dispose() { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeMonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    private readonly record struct MonitorInfo(NativeRect MonitorArea, NativeRect WorkArea, uint Flags);
}
