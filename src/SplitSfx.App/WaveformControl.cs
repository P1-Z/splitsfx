using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SplitSfx.Audio;

namespace SplitSfx.App;

public sealed class WaveformControl : FrameworkElement
{
    public static readonly DependencyProperty WaveformProperty = DependencyProperty.Register(
        nameof(Waveform), typeof(WaveformData), typeof(WaveformControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SelectionStartProperty = DependencyProperty.Register(
        nameof(SelectionStart), typeof(double), typeof(WaveformControl),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SelectionEndProperty = DependencyProperty.Register(
        nameof(SelectionEnd), typeof(double), typeof(WaveformControl),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty PlaybackPositionProperty = DependencyProperty.Register(
        nameof(PlaybackPosition), typeof(double), typeof(WaveformControl),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush SurfaceBrush = Frozen(new LinearGradientBrush(
        Color.FromRgb(15, 18, 24), Color.FromRgb(10, 12, 16), 90));
    private static readonly Brush GridTextBrush = Frozen(new SolidColorBrush(Color.FromRgb(110, 118, 132)));
    private static readonly Brush HandleBrush = Frozen(new SolidColorBrush(Color.FromRgb(242, 245, 250)));
    private static readonly Brush SelectionFillBrush = Frozen(new SolidColorBrush(Color.FromArgb(46, 205, 220, 255)));
    private static readonly Brush OutsideSelectionBrush = Frozen(new SolidColorBrush(Color.FromArgb(150, 5, 6, 9)));
    private static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(26, 29, 36)), 1));
    private static readonly Pen MidlinePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(38, 43, 52)), 1));
    private static readonly Pen FramePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(38, 43, 52)), 1));
    private static readonly Pen PlayheadPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(242, 245, 250)), 1.5));
    private static readonly Pen PlayheadGlowPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(54, 169, 190, 255)), 5));
    // Stroking the wave body with a wide translucent pen before filling it
    // puts light around the peaks. It costs nothing per frame because the wave
    // lives in the cached layer.
    private static readonly Pen WaveGlowPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(40, 169, 190, 255)), 7)
    {
        LineJoin = PenLineJoin.Round,
    });
    private static readonly Typeface GridTypeface = new("Cascadia Mono");

    private readonly Stopwatch _pressTimer = new();
    private readonly DrawingGroup _waveLayer = new();
    private RectangleGeometry _clip = new(new Rect(0, 0, 1, 1), SurfaceRadius, SurfaceRadius);
    private WaveformData? _renderedWaveform;
    private double _renderedWidth;
    private double _renderedHeight;
    private InteractionMode _mode;
    private Point _pressPoint;
    private double _anchorSeconds;

    public WaveformControl()
    {
        Focusable = true;
        Cursor = Cursors.Cross;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    public WaveformData? Waveform { get => (WaveformData?)GetValue(WaveformProperty); set => SetValue(WaveformProperty, value); }
    public double SelectionStart { get => (double)GetValue(SelectionStartProperty); set => SetValue(SelectionStartProperty, value); }
    public double SelectionEnd { get => (double)GetValue(SelectionEndProperty); set => SetValue(SelectionEndProperty, value); }
    public double PlaybackPosition { get => (double)GetValue(PlaybackPositionProperty); set => SetValue(PlaybackPositionProperty, value); }

    public event EventHandler<WaveformSelectionChangedEventArgs>? SelectionChanged;
    public event EventHandler? ExternalDragRequested;

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (ActualWidth <= 1 || ActualHeight <= 1)
            return;

        // The editor is a curved surface like every other panel, so its
        // contents are clipped to that shape instead of squaring off at the
        // corners while the frame around them curves.
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        EnsureClip(bounds);
        drawingContext.PushClip(_clip);
        drawingContext.DrawRectangle(SurfaceBrush, null, bounds);
        // The peaks and the grid only change with the source or the size, so
        // they are drawn once and replayed. Playback then costs one line and
        // two rectangles per frame instead of a full re-scan of every peak.
        EnsureStaticLayer();
        drawingContext.DrawDrawing(_waveLayer);
        DrawSelection(drawingContext);
        DrawPlaybackHead(drawingContext);
        drawingContext.Pop();
        drawingContext.DrawRoundedRectangle(null, FramePen,
            new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), SurfaceRadius, SurfaceRadius);
    }

    // Rebuilt only when the control resizes; a fresh geometry per frame would
    // allocate on every playhead tick.
    private void EnsureClip(Rect bounds)
    {
        if (_clip.Rect == bounds)
            return;
        var clip = new RectangleGeometry(bounds, SurfaceRadius, SurfaceRadius);
        clip.Freeze();
        _clip = clip;
    }

    private void EnsureStaticLayer()
    {
        if (ReferenceEquals(_renderedWaveform, Waveform)
            && Math.Abs(_renderedWidth - ActualWidth) < 0.5
            && Math.Abs(_renderedHeight - ActualHeight) < 0.5)
        {
            return;
        }

        _renderedWaveform = Waveform;
        _renderedWidth = ActualWidth;
        _renderedHeight = ActualHeight;
        using var context = _waveLayer.Open();
        DrawTimeGrid(context);
        var center = WaveCenter;
        context.DrawLine(MidlinePen, new Point(0, Math.Round(center) + 0.5), new Point(ActualWidth, Math.Round(center) + 0.5));
        if (Waveform is { PeakCount: > 0 } waveform)
            DrawWaveform(context, waveform);
    }

    private double WaveCenter => TopPadding + (ActualHeight - TopPadding) / 2;

    private const double TopPadding = 20;
    private const double SurfaceRadius = 8;

    private void DrawTimeGrid(DrawingContext drawingContext)
    {
        var duration = Waveform?.DurationSeconds ?? 0;
        if (duration <= 0)
            return;
        var targetTicks = Math.Max(2, (int)(ActualWidth / 140));
        var rawStep = duration / targetTicks;
        var exponent = Math.Pow(10, Math.Floor(Math.Log10(rawStep)));
        var normalized = rawStep / exponent;
        var step = (normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10) * exponent;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var time = 0d; time <= duration; time += step)
        {
            var x = TimeToX(time);
            drawingContext.DrawLine(GridPen, new Point(Math.Round(x) + 0.5, 0), new Point(Math.Round(x) + 0.5, ActualHeight));
            var text = new FormattedText(FormatTick(time), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                GridTypeface, 9, GridTextBrush, dpi);
            drawingContext.DrawText(text, new Point(Math.Min(x + 4, Math.Max(0, ActualWidth - text.Width - 3)), 5));
        }
    }

    private void DrawWaveform(DrawingContext drawingContext, WaveformData waveform)
    {
        var center = WaveCenter;
        var amplitude = Math.Max(1, (ActualHeight - TopPadding) / 2 - 5);
        var pixels = Math.Max(1, (int)Math.Ceiling(ActualWidth));
        var upper = new Point[pixels];
        var lower = new Point[pixels];
        for (var pixel = 0; pixel < pixels; pixel++)
        {
            var startIndex = Math.Clamp((int)((long)pixel * waveform.PeakCount / pixels), 0, waveform.PeakCount - 1);
            var endIndex = Math.Clamp((int)((long)(pixel + 1) * waveform.PeakCount / pixels), startIndex + 1, waveform.PeakCount);
            short minimum = short.MaxValue;
            short maximum = short.MinValue;
            for (var index = startIndex; index < endIndex; index++)
            {
                minimum = Math.Min(minimum, waveform.Minimums[index]);
                maximum = Math.Max(maximum, waveform.Maximums[index]);
            }
            var x = pixel + 0.5;
            // Silence still deserves a visible line rather than nothing at all.
            upper[pixel] = new Point(x, Math.Min(center - 0.5, center - maximum / (double)short.MaxValue * amplitude));
            lower[pixel] = new Point(x, Math.Max(center + 0.5, center - minimum / (double)short.MaxValue * amplitude));
        }

        // One closed body reads as a waveform; a thousand separate lines read as
        // a comb whenever the device pixel ratio is not exactly one.
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(upper[0], true, true);
            for (var index = 1; index < pixels; index++)
                context.LineTo(upper[index], true, false);
            for (var index = pixels - 1; index >= 0; index--)
                context.LineTo(lower[index], true, false);
        }
        geometry.Freeze();

        var body = new LinearGradientBrush(
            Color.FromRgb(255, 255, 255),
            Color.FromRgb(148, 156, 172),
            new Point(0, center - amplitude),
            new Point(0, center + amplitude))
        {
            MappingMode = BrushMappingMode.Absolute
        };
        body.Freeze();
        drawingContext.DrawGeometry(null, WaveGlowPen, geometry);
        drawingContext.DrawGeometry(body, null, geometry);
    }

    private void DrawSelection(DrawingContext drawingContext)
    {
        if (!HasSelection)
            return;
        var left = TimeToX(SelectionStart);
        var right = TimeToX(SelectionEnd);
        // Everything outside the range is pushed back so the selected audio is
        // what the eye lands on.
        if (left > 0)
            drawingContext.DrawRectangle(OutsideSelectionBrush, null, new Rect(0, 0, left, ActualHeight));
        if (right < ActualWidth)
            drawingContext.DrawRectangle(OutsideSelectionBrush, null, new Rect(right, 0, ActualWidth - right, ActualHeight));
        drawingContext.DrawRectangle(SelectionFillBrush, null, new Rect(left, 0, Math.Max(1, right - left), ActualHeight));
        DrawSelectionEdge(drawingContext, left);
        DrawSelectionEdge(drawingContext, right);
    }

    private void DrawSelectionEdge(DrawingContext drawingContext, double x)
    {
        drawingContext.DrawRectangle(HandleBrush, null, new Rect(x - 1, 0, 2, ActualHeight));
        var gripHeight = Math.Min(26, Math.Max(10, ActualHeight * 0.22));
        var top = (ActualHeight - gripHeight) / 2;
        drawingContext.DrawRoundedRectangle(
            HandleBrush, null, new Rect(x - 2.5, top, 5, gripHeight), 2.5, 2.5);
    }

    private void DrawPlaybackHead(DrawingContext drawingContext)
    {
        if (!double.IsFinite(PlaybackPosition) || Waveform is null)
            return;
        var x = TimeToX(PlaybackPosition);
        drawingContext.DrawLine(PlayheadGlowPen, new Point(x, 0), new Point(x, ActualHeight));
        drawingContext.DrawLine(PlayheadPen, new Point(x, 0), new Point(x, ActualHeight));
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(x - 5, 0), true, true);
            context.LineTo(new Point(x + 5, 0), true, false);
            context.LineTo(new Point(x, 7), true, false);
        }
        geometry.Freeze();
        drawingContext.DrawGeometry(HandleBrush, null, geometry);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonDown(args);
        if (Waveform is null)
            return;
        Focus();
        if (args.ClickCount == 2)
        {
            SelectionChanged?.Invoke(this, new WaveformSelectionChangedEventArgs(0, 0, true));
            args.Handled = true;
            return;
        }

        _pressPoint = args.GetPosition(this);
        _pressTimer.Restart();
        var seconds = XToTime(_pressPoint.X);
        var handleTolerance = XDistanceToTime(7);
        if (HasSelection && Math.Abs(seconds - SelectionStart) <= handleTolerance)
        {
            _mode = InteractionMode.AdjustLeft;
            Cursor = Cursors.SizeWE;
        }
        else if (HasSelection && Math.Abs(seconds - SelectionEnd) <= handleTolerance)
        {
            _mode = InteractionMode.AdjustRight;
            Cursor = Cursors.SizeWE;
        }
        else if (HasSelection && seconds > SelectionStart && seconds < SelectionEnd)
        {
            _mode = InteractionMode.ArmedForExternalDrag;
            Cursor = Cursors.Hand;
        }
        else
        {
            _mode = InteractionMode.Create;
            _anchorSeconds = seconds;
            SelectionChanged?.Invoke(this, new WaveformSelectionChangedEventArgs(seconds, seconds, false));
        }
        CaptureMouse();
        args.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        if (_mode == InteractionMode.None || Waveform is null || args.LeftButton != MouseButtonState.Pressed)
        {
            UpdateHoverCursor(args.GetPosition(this).X);
            return;
        }

        var point = args.GetPosition(this);
        var seconds = XToTime(point.X);
        switch (_mode)
        {
            case InteractionMode.Create:
                SelectionChanged?.Invoke(this, new WaveformSelectionChangedEventArgs(_anchorSeconds, seconds, false));
                break;
            case InteractionMode.AdjustLeft:
                SelectionChanged?.Invoke(this, new WaveformSelectionChangedEventArgs(Math.Min(seconds, SelectionEnd), SelectionEnd, false));
                break;
            case InteractionMode.AdjustRight:
                SelectionChanged?.Invoke(this, new WaveformSelectionChangedEventArgs(SelectionStart, Math.Max(seconds, SelectionStart), false));
                break;
            case InteractionMode.ArmedForExternalDrag:
                var distance = Math.Abs(point.X - _pressPoint.X) + Math.Abs(point.Y - _pressPoint.Y);
                if (distance >= 6 && _pressTimer.ElapsedMilliseconds >= 100)
                {
                    _mode = InteractionMode.None;
                    ReleaseMouseCapture();
                    Cursor = Cursors.Arrow;
                    ExternalDragRequested?.Invoke(this, EventArgs.Empty);
                }
                break;
        }
        args.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonUp(args);
        if (_mode is InteractionMode.Create or InteractionMode.AdjustLeft or InteractionMode.AdjustRight)
        {
            var point = args.GetPosition(this);
            var seconds = XToTime(point.X);
            var start = _mode == InteractionMode.Create ? Math.Min(_anchorSeconds, seconds)
                : _mode == InteractionMode.AdjustLeft ? Math.Min(seconds, SelectionEnd)
                : SelectionStart;
            var end = _mode == InteractionMode.Create ? Math.Max(_anchorSeconds, seconds)
                : _mode == InteractionMode.AdjustRight ? Math.Max(seconds, SelectionStart)
                : SelectionEnd;
            SelectionChanged?.Invoke(this, new WaveformSelectionChangedEventArgs(start, end, true));
        }
        _mode = InteractionMode.None;
        _pressTimer.Stop();
        ReleaseMouseCapture();
        UpdateHoverCursor(args.GetPosition(this).X);
        args.Handled = true;
    }

    private void UpdateHoverCursor(double x)
    {
        if (!HasSelection)
        {
            Cursor = Cursors.Cross;
            return;
        }
        var seconds = XToTime(x);
        var tolerance = XDistanceToTime(7);
        Cursor = Math.Abs(seconds - SelectionStart) <= tolerance || Math.Abs(seconds - SelectionEnd) <= tolerance
            ? Cursors.SizeWE
            : seconds > SelectionStart && seconds < SelectionEnd ? Cursors.Hand : Cursors.Cross;
    }

    private bool HasSelection => SelectionEnd - SelectionStart > 0.00001;
    private double XToTime(double x) => Waveform is null ? 0 : Math.Clamp(x / Math.Max(1, ActualWidth) * Waveform.DurationSeconds, 0, Waveform.DurationSeconds);
    private double TimeToX(double time) => Waveform is null ? 0 : Math.Clamp(time / Math.Max(0.000001, Waveform.DurationSeconds) * ActualWidth, 0, ActualWidth);
    private double XDistanceToTime(double x) => Waveform is null ? 0 : x / Math.Max(1, ActualWidth) * Waveform.DurationSeconds;
    private static string FormatTick(double seconds) => seconds >= 60
        ? $"{(int)(seconds / 60):00}:{seconds % 60:00.0}"
        : $"{seconds:0.000}s";

    private enum InteractionMode { None, Create, AdjustLeft, AdjustRight, ArmedForExternalDrag }
}

public sealed class WaveformSelectionChangedEventArgs(double startSeconds, double endSeconds, bool isFinal) : EventArgs
{
    public double StartSeconds { get; } = startSeconds;
    public double EndSeconds { get; } = endSeconds;
    public bool IsFinal { get; } = isFinal;
}
