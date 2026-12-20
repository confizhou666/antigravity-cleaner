using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AntigravityCleaner.Ui;

namespace AntigravityCleaner;

public partial class MainWindow
{
    private sealed record PendingCapture(object View, bool Dark, Rect Viewport,
        List<(CleanupActionKey Key, InspectorActionVm Item, RowAnnihilationLayer.Snapshot Image)> Rows);

    private IEnumerable<ListBoxItem> GetRealizedPendingRows()
    {
        // A visual-tree traversal sees only virtualized containers the viewport
        // allocated, not every item in the potentially very large ItemsSource.
        if (!TopItemsList.IsVisible) yield break;
        foreach (var item in Descendants<ListBoxItem>(TopItemsList))
            if (item.Content is InspectorActionVm) yield return item;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0, count = VisualTreeHelper.GetChildrenCount(parent); i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                yield return match;
                continue;
            }
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private Rect PendingViewport()
    {
        var presenter = Descendants<ScrollContentPresenter>(TopItemsList).FirstOrDefault();
        if (presenter == null) return Rect.Empty;
        var viewport = PendingAnnihilation.BoundsOf(presenter);
        if (!viewport.IsEmpty) viewport.Intersect(new Rect(PendingAnnihilation.RenderSize));
        return viewport;
    }

    private PendingCapture? CapturePendingRows()
    {
        PendingAnnihilation.ResetFrameMetrics();
        if (!CanPlayCleanupPolish || !PendingAnnihilation.IsVisible || !TopItemsList.IsVisible || TopItemsList.ItemsSource is not { } view)
            return null;

        try
        {
            var viewport = PendingViewport();
            if (viewport.IsEmpty || viewport.Width < 16 || viewport.Height < 16) return null;
            var sources = new List<FrameworkElement>();
            foreach (var item in GetRealizedPendingRows())
            {
                // Capture only the transparent foreground template, not
                // selection/hover backdrops or the rest of the desktop.
                var row = GetPendingForeground(item);
                if (row != null) sources.Add(row);
            }
            sources.Sort((a, b) => PendingAnnihilation.BoundsOf(a).Top.CompareTo(PendingAnnihilation.BoundsOf(b).Top));
            var rows = new List<(CleanupActionKey, InspectorActionVm, RowAnnihilationLayer.Snapshot)>();
            foreach (var image in PendingAnnihilation.Capture(sources, viewport))
            {
                if (image.Visual.DataContext is InspectorActionVm { Action.TargetPath: not null } item)
                    rows.Add((CleanupActionKey.From(item.Action), item, image));
            }
            return new(view, _prefs.IsDarkTheme, viewport, rows);
        }
        catch (InvalidOperationException ex)
        {
            Debug.WriteLine($"Skipped row snapshots: {ex.Message}");
            return null;
        }
    }

    private async Task<bool> AnimateVerifiedRowsAsync(PendingCapture? capture, ApplyResult? result, Action foregroundGone)
    {
        if (capture == null || result == null || result.VerifiedVisualActions.Count == 0
            || !CanPlayCleanupPolish || !TopItemsList.IsVisible
            || _prefs.IsDarkTheme != capture.Dark || !ReferenceEquals(capture.View, TopItemsList.ItemsSource))
            return false;
        try
        {
            var viewport = PendingViewport();
            if (!RowAnnihilationLayer.SamePosition(capture.Viewport, viewport)) return false;
            var verified = new List<RowAnnihilationLayer.Snapshot>();
            foreach (var (key, item, image) in capture.Rows)
            {
                if (!result.VerifiedVisualActions.Contains(key) || !ReferenceEquals(item, image.Visual.DataContext)
                    || !RowAnnihilationLayer.SamePosition(image.Bounds, PendingAnnihilation.BoundsOf(image.Visual)))
                    continue;
                verified.Add(image);
            }
            if (verified.Count == 0) return false;
            _isReclaimAnimating = true;
            var metrics = await PendingAnnihilation.PlayAsync(verified, viewport, foregroundGone);
            if (metrics == null) return false;
            AppendLog(metrics.LogLine);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Debug.WriteLine($"Skipped row animation: {ex.Message}");
            PendingAnnihilation.Cancel();
            return false;
        }
        finally
        {
            capture.Rows.Clear();
            _isReclaimAnimating = false;
        }
    }

    private async Task<Dictionary<CleanupActionKey, double>?> FinishPendingRowTransitionAsync(Task<bool> transition)
    {
        bool finished = await transition;
        var previous = finished && !_cleanupWindowClosed ? CaptureSurvivorPositions() : null;
        PendingAnnihilation.ReleaseMaskedRows();
        return previous;
    }

    private Dictionary<CleanupActionKey, double>? CaptureSurvivorPositions()
    {
        if (!TopItemsList.IsVisible || !CanPlayCleanupPolish) return null;
        var viewport = PendingViewport();
        if (viewport.IsEmpty) return null;
        var positions = new Dictionary<CleanupActionKey, double>();
        foreach (var container in GetRealizedPendingRows())
        {
            if (container.Content is not InspectorActionVm { Action.TargetPath: not null } item) continue;
            var b = PendingAnnihilation.BoundsOf(container);
            if (!b.IsEmpty && b.IntersectsWith(viewport))
                positions.TryAdd(CleanupActionKey.From(item.Action), b.Y);
        }
        return positions;
    }

    private void PlayPendingCompaction(Dictionary<CleanupActionKey, double>? previous)
    {
        if (previous == null || previous.Count == 0 || !TopItemsList.IsVisible
            || !CanPlayCleanupPolish) return;

        // Refresh the actual binding first, then ease surviving realized rows
        // from their old coordinates into the newly compacted layout.
        TopItemsList.UpdateLayout();
        foreach (var container in GetRealizedPendingRows())
        {
            if (container.Content is not InspectorActionVm { Action.TargetPath: not null } item
                || !previous.TryGetValue(CleanupActionKey.From(item.Action), out double from)) continue;
            var b = PendingAnnihilation.BoundsOf(container);
            if (b.IsEmpty) continue;
            double offset = from - b.Y;
            if (offset <= .75 || offset > 600
                || !ReferenceEquals(container.RenderTransform, Transform.Identity)) continue;

            var translation = new TranslateTransform(0, offset);
            container.SetCurrentValue(RenderTransformProperty, translation);
            var move = new DoubleAnimation(offset, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            move.Completed += (_, _) => Reset();
            container.DataContextChanged += OnRecycled;
            container.Unloaded += OnUnloaded;
            translation.BeginAnimation(TranslateTransform.YProperty, move);
            void OnRecycled(object sender, DependencyPropertyChangedEventArgs e) => Reset();
            void OnUnloaded(object sender, RoutedEventArgs e) => Reset();
            void Reset()
            {
                container.DataContextChanged -= OnRecycled;
                container.Unloaded -= OnUnloaded;
                translation.BeginAnimation(TranslateTransform.YProperty, null);
                if (ReferenceEquals(container.RenderTransform, translation))
                    container.SetCurrentValue(RenderTransformProperty, Transform.Identity);
            }
        }
    }

    private void PendingScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.HorizontalChange != 0) PendingAnnihilation?.Cancel();
    }

    private static FrameworkElement? GetPendingForeground(DependencyObject parent)
    {
        for (int i = 0, count = VisualTreeHelper.GetChildrenCount(parent); i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement { Name: "AnnihilationContent" } foreground) return foreground;
            var subtree = GetPendingForeground(child);
            if (subtree != null) return subtree;
        }
        return null;
    }
}
