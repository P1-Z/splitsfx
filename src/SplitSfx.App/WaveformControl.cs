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
        new FrameworkPropertyMetadata(double.NaN, (owner, _) => ((WaveformControl)owner).PositionPlayhead()));

    private static readonly Pen MidlinePen = Frozen(new Pen(Palette.Rule, 1));
    private static readonly Pen FramePen = Frozen(new Pen(Palette.Rule, 1));
    private static readonly Pen PlayheadPen = Frozen(new Pen(Palette.Text, 1));
    private static readonly Pen PlayheadOutline = Frozen(new Pen(Palette.Field, 3));
    private static readonly Geometry PlayheadTip = Frozen(Geometry.Parse("M -4,0 L 4,0 0,6 Z"));
    private static readonly Typeface GridTypeface = new("Segoe UI");
    private readonly TranslateTransform _playheadOffset = new();
    private readonly DrawingGroup _playhead = new();

    private readonly Stopwatch _pressTimer = new();
    private readonly DrawingGroup _waveLayer = new();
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
        _playhead.Transform = _playheadOffset;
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

        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        drawingContext.DrawRectangle(Palette.Field, null, bounds);
        // The peaks and the grid only change with the source or the size, so
        // they are drawn once and replayed. Playback then costs one line and
        // two rectangles per frame instead of a full re-scan of every peak.
        EnsureStaticLayer();
        drawingContext.DrawDrawing(_waveLayer);
        DrawSelection(drawingContext);
        PositionPlayhead();
        drawingContext.DrawDrawing(_playhead);
        drawingContext.DrawRectangle(null, FramePen,
            new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1));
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
        if (_renderedHeight != ActualHeight)
        {
            using var head = _playhead.Open();
            head.DrawLine(PlayheadOutline, new Point(0, 0), new Point(0, ActualHeight));
            head.DrawLine(PlayheadPen, new Point(0, 0), new Point(0, ActualHeight));
            head.DrawGeometry(Palette.Text, null, PlayheadTip);
        }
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
            var text = new FormattedText(FormatTick(time), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                GridTypeface, 10, Palette.Muted, dpi);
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
        drawingContext.DrawGeometry(Palette.Wave, null, geometry);
    }

    private void DrawSelection(DrawingContext drawingContext)
    {
        if (!HasSelection)
            return;
        var left = TimeToX(SelectionStart);
        var right = TimeToX(SelectionEnd);
        if (left > 0)
            drawingContext.DrawRectangle(Palette.RangeShade, null, new Rect(0, 0, left, ActualHeight));
        if (right < ActualWidth)
            drawingContext.DrawRectangle(Palette.RangeShade, null, new Rect(right, 0, ActualWidth - right, ActualHeight));
        DrawSelectionEdge(drawingContext, left);
        DrawSelectionEdge(drawingContext, right);
    }

    private void DrawSelectionEdge(DrawingContext drawingContext, double x)
    {
        // Same trick as the playhead: cut the ground out first so the handle
        // survives crossing the wave body.
        var edge = Math.Round(x);
        drawingContext.DrawRectangle(Palette.Field, null, new Rect(edge - 3, 0, 6, ActualHeight));
        drawingContext.DrawRectangle(Palette.Accent, null, new Rect(edge - 1, 0, 2, ActualHeight));
        var gripHeight = Math.Min(26, Math.Max(10, ActualHeight * 0.22));
        var top = Math.Round((ActualHeight - gripHeight) / 2);
        drawingContext.DrawRectangle(Palette.Accent, null, new Rect(edge - 3, top, 6, gripHeight));
    }

    private void PositionPlayhead()
    {
        var visible = double.IsFinite(PlaybackPosition) && Waveform is not null;
        _playhead.Opacity = visible ? 1 : 0;
        if (visible)
            _playheadOffset.X = Math.Round(TimeToX(PlaybackPosition)) + 0.5;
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
