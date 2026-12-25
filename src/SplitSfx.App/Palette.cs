using System.Windows.Media;

namespace SplitSfx.App;

public static class Palette
{
    public static Brush Canvas { get; } = Solid(0xff181b1e);
    public static Brush Panel { get; } = Solid(0xff202428);
    public static Brush Field { get; } = Solid(0xff14171a);
    public static Brush Control { get; } = Solid(0xff2a3035);
    public static Brush Hover { get; } = Solid(0xff353e44);
    public static Brush Rule { get; } = Solid(0xff41494e);
    public static Brush Thumb { get; } = Solid(0xff77878c);
    public static Brush Text { get; } = Solid(0xffe6ebed);
    public static Brush Muted { get; } = Solid(0xffa6b2b7);
    public static Brush Accent { get; } = Solid(0xff99dccc);
    public static Brush Selected { get; } = Solid(0xff294744);
    public static Brush Wave { get; } = Solid(0xff85b9ae);
    public static Brush RangeShade { get; } = Solid(0x8814171a);

    private static Brush Solid(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }
}
