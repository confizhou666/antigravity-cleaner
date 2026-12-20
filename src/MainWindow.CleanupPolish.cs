using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AntigravityCleaner;

public partial class MainWindow
{
    private const double SummaryTweenMs = 535;
    private const double ReviewTweenMs = 290;
    private static readonly string[] TweenUnits = ["B", "KB", "MB", "GB", "TB"];

    internal sealed record CleanupPolishMetrics(long FromBytes, long ToBytes, int DistinctNumberValues,
        double FromSelectedWidth, double ToSelectedWidth, double MinProtectedWidth, int Frames,
        double ElapsedMs, double MeanMs, double P95Ms, double ReviewRevealMs);

    internal CleanupPolishMetrics? LastCleanupPolishMetrics { get; private set; }
    // An isolated check can opt out like reduced motion; it cannot override
    // a disabled Windows animation setting or enable otherwise invalid motion.
    internal Func<bool>? CleanupMotionPreferenceOverride { get; set; }
    private bool CanPlayCleanupPolish => !_cleanupWindowClosed && IsVisible
        && WindowState != WindowState.Minimized && SystemParameters.ClientAreaAnimation
        && (CleanupMotionPreferenceOverride?.Invoke() ?? true);

    private sealed record BandShot(string Key, AnatomySegment Segment, double X, double Width,
        Brush? Fill, Brush? Stroke, Thickness StrokeWidth, double BackgroundOpacity,
        Brush? Focus, Thickness FocusWidth, double Opacity);

    private sealed record CleanupPolishStart(long Bytes, double Width, BandShot[] Bands);

    private sealed record BandTween(string Key, BandShot? Before, BandShot? After,
        double FromX, double ToX, Border Shape, Grid Host, UIElement? OldLabel, UIElement? NewLabel)
    {
        internal bool Protected => (Before ?? After)!.Segment.IsVault;
    }

    private Action? _finishCleanupPolish;
    private double _cleanupResultRevealMs;

    private CleanupPolishStart? CaptureCleanupPolishStart()
    {
        if (!CanPlayCleanupPolish) return null;
        return new(_heroCurrentDisplayedBytes, AnatomyBarGrid.ActualWidth, CaptureBandGeometry());
    }

    private BandShot[] CaptureBandGeometry(bool usePlannedGeometry = false)
    {
        var shots = new List<BandShot>(_anatomyVisuals.Count + 1);
        foreach (var visual in _anatomyVisuals) Add(visual);
        if (_vaultBlockVisual is { } vault) Add(vault);
        return shots.ToArray();

        void Add(AnatomyBlockVisual visual)
        {
            double width = usePlannedGeometry ? visual.PlannedWidth : visual.Block.ActualWidth;
            if (width <= 0 || (!usePlannedGeometry && !visual.Block.IsVisible)) return;
            double x = usePlannedGeometry ? visual.PlannedX : visual.Block.TranslatePoint(new Point(), AnatomyBarGrid).X;
            var seg = visual.Segment;
            string key = seg.IsVault ? "protected" : seg.IsMerged
                ? (seg.IsSelected ? "other-selected" : "other-unselected")
                : "category-" + seg.Category;
            shots.Add(new(key, seg, x, width, visual.BgLayer.Background, visual.BgLayer.BorderBrush,
                visual.BgLayer.BorderThickness, visual.BgLayer.Opacity, visual.FocusOverlay.BorderBrush,
                visual.FocusOverlay.BorderThickness, visual.Block.Opacity));
        }
    }

    private UIElement? MakeBandLabel(BandShot? shot)
        => shot == null ? null : shot.Segment.IsVault
            ? BuildVaultBlockContent(shot.Segment, shot.Width)
            : BuildCategoryBlockContent(shot.Segment, shot.Width, shot.Segment.IsSelected);

    private void StartCleanupPolish(CleanupPolishStart? before)
    {
        if (before == null) return;
        StopCleanupPolish();
        long goal = _heroCurrentDisplayedBytes;
        if (!CanPlayCleanupPolish)
        {
            HeroSizeText.Text = Formatters.FormatSize(goal);
            return;
        }
        // New work can legitimately appear during the rescan. Only animate a
        // decrease, and never use the removed-byte estimate as the endpoint.
        bool animateNumber = before.Bytes > goal;
        // Rebuild already calculated the destination geometry from the same
        // segment widths given to WPF. Don't force a layout/present of the
        // final composition before showing the interpolated composition.
        var after = CaptureBandGeometry(usePlannedGeometry: true);
        double fromSelected = before.Bands.Where(b => b.Segment.IsSelected).Sum(b => b.Width);
        double toSelected = after.Where(b => b.Segment.IsSelected).Sum(b => b.Width);
        bool geometryCompatible = Math.Abs(AnatomyBarGrid.ActualWidth - before.Width) < 2
            && before.Width > 30 && before.Bands.Length > 0;
        bool animateBand = animateNumber && geometryCompatible && BandGeometryChanged(before.Bands, after);
        if (!animateNumber && !animateBand) return;

        var tweens = animateBand ? MakeBandTweens(before.Bands, after) : [];
        if (animateBand)
        {
            AnatomyBarGrid.Opacity = 0;
            AnatomyBarGrid.IsHitTestVisible = false;
            if (after.Length == 0) AnatomyEmptyState.Opacity = 0;
        }
        string startingLabel = Formatters.FormatSize(before.Bytes);
        string actualLabel = Formatters.FormatSize(goal);
        string previousLabel = startingLabel;
        var startUnit = CapacityUnit.For(before.Bytes);
        double previousShown = startUnit.ShownBytes(before.Bytes);
        double terminalShown = CapacityUnit.For(goal).ShownBytes(goal);
        int distinct = animateNumber ? 1 : 0;
        if (animateNumber) HeroSizeText.Text = startingLabel;
        var clock = Stopwatch.StartNew();
        var previousFrame = TimeSpan.MinValue;
        var frameIntervals = new List<double>(128);
        double previousTick = 0;
        double minProtection = double.PositiveInfinity;
        bool finished = false;
        int frames = 0;

        void RenderState(double linear)
        {
            // Smooth acceleration and deceleration for the storage geometry.
            double ease = linear * linear * (3 - 2 * linear);
            if (animateNumber)
            {
                string label = actualLabel;
                if (linear < 1)
                {
                    long value = (long)Math.Round(goal + (before.Bytes - goal) * (1 - ease));
                    var unit = startUnit;
                    double shown = unit.ShownBytes(value);
                    // Keep the familiar unit until its precision would show
                    // a false zero or go below the real terminal label.
                    if (shown < terminalShown || (value > 0 && shown == 0))
                    {
                        unit = CapacityUnit.For(value);
                        shown = unit.ShownBytes(value);
                    }
                    // A unit change can round differently. A frame may stand
                    // still, but the displayed capacity must never rise.
                    if (shown <= previousShown && shown >= terminalShown)
                    {
                        previousShown = shown;
                        label = unit.Format(value);
                    }
                    else label = previousLabel;
                }
                if (label != previousLabel)
                {
                    previousLabel = label;
                    distinct++;
                    HeroSizeText.Text = label;
                }
            }
            foreach (var tween in tweens)
            {
                double width = Mix(tween.Before?.Width ?? 0, tween.After?.Width ?? 0, ease);
                double x = Mix(tween.FromX, tween.ToX, ease);
                tween.Host.Width = Math.Max(0, width);
                Canvas.SetLeft(tween.Host, x);
                double oldOpacity = tween.Before?.Opacity ?? 0;
                double newOpacity = tween.After?.Opacity ?? 0;
                // Width, rather than a fade, removes a cleared band. A surviving
                // protected band retains an opaque hatch throughout geometry changes.
                tween.Host.Opacity = tween.Before == null ? newOpacity * ease
                    : tween.After == null ? oldOpacity : Mix(oldOpacity, newOpacity, ease);
                if (tween.OldLabel != null)
                    tween.OldLabel.Opacity = tween.NewLabel == null
                        ? (tween.After != null ? 1 : Math.Clamp((width - 16) / 45, 0, 1))
                        : 1 - Math.Clamp((linear - .12) / .53, 0, 1);
                if (tween.NewLabel != null)
                    tween.NewLabel.Opacity = tween.OldLabel == null ? ease
                        : Math.Clamp((linear - .24) / .5, 0, 1);
                if (tween.Protected && tween.Before != null && tween.After != null)
                    minProtection = Math.Min(minProtection, width);
            }
            if (animateBand && after.Length == 0)
                AnatomyEmptyState.Opacity = Math.Clamp((linear - .50) / .50, 0, 1);
        }

        void Tick(object? sender, EventArgs e)
        {
            if (!CanPlayCleanupPolish)
            {
                StopCleanupPolish();
                return;
            }
            if (e is not RenderingEventArgs args || args.RenderingTime == previousFrame) return;
            previousFrame = args.RenderingTime;
            double now = clock.Elapsed.TotalMilliseconds;
            if (previousTick > 0) frameIntervals.Add(now - previousTick);
            previousTick = now;
            frames++;
            double linear = Math.Clamp(now / SummaryTweenMs, 0, 1);
            RenderState(linear);
            if (linear >= 1)
            {
                finished = true;
                StopCleanupPolish();
            }
        }

        _finishCleanupPolish = () =>
        {
            CompositionTarget.Rendering -= Tick;
            if (animateNumber) HeroSizeText.Text = actualLabel;
            AnatomyTransitionOverlay.Children.Clear();
            AnatomyBarGrid.Opacity = 1;
            AnatomyBarGrid.IsHitTestVisible = true;
            AnatomyEmptyState.Opacity = 1;
            if (!finished || frameIntervals.Count == 0) return;
            frameIntervals.Sort();
            LastCleanupPolishMetrics = new(before.Bytes, goal, distinct, fromSelected, toSelected,
                double.IsFinite(minProtection) ? minProtection : 0, frames, clock.Elapsed.TotalMilliseconds,
                frameIntervals.Average(), frameIntervals[(int)Math.Ceiling(frameIntervals.Count * .95) - 1],
                _cleanupResultRevealMs);
        };
        RenderState(0);
        CompositionTarget.Rendering += Tick;
    }

    private static bool BandGeometryChanged(BandShot[] before, BandShot[] after)
        => before.Length != after.Length || before.Zip(after).Any(x => x.First.Key != x.Second.Key
            || Math.Abs(x.First.X - x.Second.X) > .5 || Math.Abs(x.First.Width - x.Second.Width) > .5);

    private BandTween[] MakeBandTweens(BandShot[] before, BandShot[] after)
    {
        var oldMap = before.ToDictionary(b => b.Key, StringComparer.Ordinal);
        var newMap = after.ToDictionary(b => b.Key, StringComparer.Ordinal);
        var keys = before.Select(b => b.Key).Concat(after.Select(b => b.Key)).Distinct(StringComparer.Ordinal);
        var result = new List<BandTween>();
        foreach (string key in keys)
        {
            oldMap.TryGetValue(key, out var start);
            newMap.TryGetValue(key, out var end);
            var style = end ?? start!;
            var background = new Border
            {
                Background = style.Fill, BorderBrush = style.Stroke, BorderThickness = style.StrokeWidth,
                Opacity = style.BackgroundOpacity, SnapsToDevicePixels = true
            };
            var host = new Grid { ClipToBounds = true, SnapsToDevicePixels = true, Height = AnatomyBarGrid.ActualHeight };
            host.Children.Add(background);
            var oldLabel = MakeBandLabel(start);
            var newLabel = MakeBandLabel(end);
            // One identical label is enough; otherwise blend typography without
            // scaling glyphs or fading the protected hatch behind them.
            if (start != null && end != null && start.Segment.Bytes == end.Segment.Bytes
                && start.Segment.ShortName == end.Segment.ShortName && Math.Abs(start.Width - end.Width) < 4)
                newLabel = null;
            if (oldLabel != null) host.Children.Add(oldLabel);
            if (newLabel != null) host.Children.Add(newLabel);
            if (style.FocusWidth != default)
                host.Children.Add(new Border { BorderBrush = style.Focus, BorderThickness = style.FocusWidth });
            AnatomyTransitionOverlay.Children.Add(host);
            Panel.SetZIndex(host, style.Segment.IsVault ? 2 : style.Segment.IsSelected ? 0 : 1);
            result.Add(new(key, start, end, start?.X ?? CollapsedPosition(after, oldMap, key),
                end?.X ?? CollapsedPosition(before, newMap, key), background, host, oldLabel, newLabel));
        }
        return result.ToArray();
    }

    private static double CollapsedPosition(BandShot[] trace, Dictionary<string, BandShot> other, string key)
    {
        bool found = false;
        double previousEnd = 0;
        foreach (var entry in trace)
        {
            if (entry.Key == key) { found = true; continue; }
            if (!other.TryGetValue(entry.Key, out var match)) continue;
            if (found) return match.X;
            previousEnd = match.X + match.Width;
        }
        return previousEnd;
    }

    private static double Mix(double from, double to, double progress) => from + (to - from) * progress;

    private readonly record struct CapacityUnit(int Index, double Divisor)
    {
        internal static CapacityUnit For(long value)
        {
            int unit = 0;
            double divisor = 1;
            while (unit < TweenUnits.Length - 1 && value >= divisor * 1024)
            {
                divisor *= 1024;
                unit++;
            }
            return new(unit, divisor);
        }

        internal double ShownBytes(long bytes) => Index == 0 ? bytes : Math.Round(bytes / Divisor, 2) * Divisor;
        internal string Format(long bytes) => Index == 0 ? $"{bytes} B" : $"{bytes / Divisor:0.00} {TweenUnits[Index]}";
    }

    private void StopCleanupPolish()
    {
        var finish = _finishCleanupPolish;
        _finishCleanupPolish = null;
        finish?.Invoke();
    }

    private void ResetCleanupPolish()
    {
        StopCleanupPolish();
        ResetCleanupResultReveal();
        LastCleanupPolishMetrics = null;
        _cleanupResultRevealMs = 0;
    }

    private void RevealCleanupResult()
    {
        if (!CanPlayCleanupPolish) return;
        _cleanupResultRevealMs = ReviewTweenMs;
        if (LastCleanupPolishMetrics is { } current)
            LastCleanupPolishMetrics = current with { ReviewRevealMs = ReviewTweenMs };
        Reveal(ReviewPanel, 5, .36);
        Reveal(ToastBanner, 7, .28);

        static void Reveal(FrameworkElement visual, double dy, double alpha)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            var move = new DoubleAnimation(dy, 0, TimeSpan.FromMilliseconds(ReviewTweenMs))
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
            var fade = new DoubleAnimation(alpha, 1, TimeSpan.FromMilliseconds(ReviewTweenMs))
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
            var transform = new TranslateTransform();
            visual.RenderTransform = transform;
            move.Completed += (_, _) =>
            {
                if (ReferenceEquals(visual.RenderTransform, transform)) visual.RenderTransform = Transform.Identity;
            };
            transform.BeginAnimation(TranslateTransform.YProperty, move);
            visual.BeginAnimation(OpacityProperty, fade);
        }
    }

    private void ResetCleanupResultReveal()
    {
        ReviewPanel.BeginAnimation(OpacityProperty, null);
        ToastBanner.BeginAnimation(OpacityProperty, null);
        ReviewPanel.RenderTransform = Transform.Identity;
        ToastBanner.RenderTransform = Transform.Identity;
    }
}
