using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace SplitSfx.App;

public partial class DragBadgeWindow : Window
{
    private const int GwlExstyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolwindow = 0x80;
    private const int WsExNoactivate = 0x08000000;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(16) };

    public DragBadgeWindow(string label)
    {
        InitializeComponent();
        BadgeText.Text = label;
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = GetWindowLongPtr(handle, GwlExstyle).ToInt64();
            SetWindowLongPtr(handle, GwlExstyle, new IntPtr(style | WsExTransparent | WsExToolwindow | WsExNoactivate));
        };
        _timer.Tick += (_, _) => FollowCursor();
    }

    public void Start()
    {
        Show();
        FollowCursor();
        _timer.Start();
    }

    public void Finish()
    {
        _timer.Stop();
        Hide();
    }

    private void FollowCursor()
    {
        if (!GetCursorPos(out var point))
            return;
        var source = PresentationSource.FromVisual(this);
        var scaleX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1;
        var scaleY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1;
        Left = point.X * scaleX + 18;
        Top = point.Y * scaleY + 22;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr newStyle);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }
}
