using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SplitSfx.App;

/// <summary>
/// Eased mouse-wheel scrolling for pixel-scrolling item hosts. WPF moves the
/// viewport in one discrete jump per notch; the same distance is animated here
/// so long result lists read as continuous motion. Successive notches extend
/// the pending target instead of restarting, which keeps fast flicks fluid.
/// </summary>
public static class SmoothScroll
{
    private const double NotchDistance = 132;
    private static readonly Duration GlideDuration = new(TimeSpan.FromMilliseconds(145));

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false, OnEnabledChanged));

    private static readonly DependencyProperty GlideOffsetProperty = DependencyProperty.RegisterAttached(
        "GlideOffset", typeof(double), typeof(SmoothScroll), new PropertyMetadata(0d, OnGlideOffsetChanged));

    private static readonly DependencyProperty PendingOffsetProperty = DependencyProperty.RegisterAttached(
        "PendingOffset", typeof(double), typeof(SmoothScroll), new PropertyMetadata(0d));

    private static readonly DependencyProperty IsGlidingProperty = DependencyProperty.RegisterAttached(
        "IsGliding", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false));

    private static readonly DependencyProperty ViewerProperty = DependencyProperty.RegisterAttached(
        "Viewer", typeof(ScrollViewer), typeof(SmoothScroll), new PropertyMetadata(null));

    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    private static void OnEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not FrameworkElement host)
            return;
        host.PreviewMouseWheel -= HandleMouseWheel;
        host.PreviewMouseDown -= HandleMouseDown;
        if (args.NewValue is true)
        {
            host.PreviewMouseWheel += HandleMouseWheel;
            host.PreviewMouseDown += HandleMouseDown;
        }
    }

    private static void OnGlideOffsetChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        // The animation is the only writer while a glide is running; the value
        // reverting after a cancelled glide must not drag the viewport with it.
        if (element is ScrollViewer viewer && (bool)viewer.GetValue(IsGlidingProperty))
            viewer.ScrollToVerticalOffset((double)args.NewValue);
    }

    private static void HandleMouseWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Handled || ResolveViewer((DependencyObject)sender) is not { } viewer)
            return;
        if (viewer.ScrollableHeight <= 0 || args.Delta == 0)
            return;

        var pending = (double)viewer.GetValue(PendingOffsetProperty);
        var continuing = (bool)viewer.GetValue(IsGlidingProperty)
            && Math.Sign(pending - viewer.VerticalOffset) == -Math.Sign(args.Delta);
        var origin = continuing ? pending : viewer.VerticalOffset;
        var target = Math.Clamp(
            origin - args.Delta * NotchDistance / Mouse.MouseWheelDeltaForOneLine,
            0,
            viewer.ScrollableHeight);
        args.Handled = true;
        if (Math.Abs(target - viewer.VerticalOffset) < 0.5)
        {
            CancelGlide(viewer);
            viewer.ScrollToVerticalOffset(target);
            return;
        }

        viewer.SetValue(PendingOffsetProperty, target);
        viewer.SetValue(IsGlidingProperty, true);
        var glide = new DoubleAnimation
        {
            From = viewer.VerticalOffset,
            To = target,
            Duration = GlideDuration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        glide.Completed += (_, _) => viewer.SetValue(IsGlidingProperty, false);
        viewer.BeginAnimation(GlideOffsetProperty, glide, HandoffBehavior.SnapshotAndReplace);
    }

    // Grabbing the scrollbar or the content hands control straight back.
    private static void HandleMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (ResolveViewer((DependencyObject)sender) is not { } viewer)
            return;
        CancelGlide(viewer);
    }

    private static void CancelGlide(ScrollViewer viewer)
    {
        viewer.SetValue(IsGlidingProperty, false);
        viewer.BeginAnimation(GlideOffsetProperty, null);
    }

    private static ScrollViewer? ResolveViewer(DependencyObject host)
    {
        if (host.GetValue(ViewerProperty) is ScrollViewer cached)
            return cached;
        var viewer = host as ScrollViewer ?? FindDescendant(host);
        if (viewer is not null)
            host.SetValue(ViewerProperty, viewer);
        return viewer;
    }

    private static ScrollViewer? FindDescendant(DependencyObject parent)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollViewer viewer)
                return viewer;
            if (FindDescendant(child) is { } nested)
                return nested;
        }
        return null;
    }
}
