using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AntigravityCleaner.Ui;

// One viewport surface. Sources are transparent snapshots of the *actual* item
// template; neither screenshots nor any of their pixels leave this process.
public sealed class RowAnnihilationLayer : FrameworkElement
{
    private const int Buckets = 64;
    private const int MaxRows = 20;
    private const int MaxPixels = 2_000_000;
    private const double Dissolve = .39;

    internal sealed record Snapshot(FrameworkElement Visual, Rect Bounds, int Width, int Height,
        double DpiX, double DpiY, int[] Pixels);

    internal sealed record FrameStats(int Rows, int Grains, int Frames, double ElapsedMs,
        double MeanMs, double P95Ms, double MaxMs, bool Degraded)
    {
        internal string LogLine => FormattableString.Invariant(
            $"[行像素动画] {Rows} 行 · {Grains} 颗粒 · {Frames} 渲染间隔 · 总计 {ElapsedMs:F1} ms · 均值 {MeanMs:F2} ms · P95 {P95Ms:F2} ms · 最长 {MaxMs:F2} ms · 降级 {(Degraded ? "是" : "否")}");
    }

    private sealed class Ink(Color color)
    {
        internal readonly Brush?[] Levels = new Brush[16];
        internal Brush Brush(int level)
        {
            if (Levels[level] != null) return Levels[level]!;
            var brush = new SolidColorBrush(color) { Opacity = (level + 1) / 16.0 };
            brush.Freeze();
            return Levels[level] = brush;
        }
    }

    private readonly record struct Grain(double X, double Y, double Birth, double Life,
        double Size, double Vx, double Vy, double Curl, double Phase, Ink Color);

    private sealed class Row(Snapshot source, double delay, WriteableBitmap bitmap,
        int[] heads, int[] next)
    {
        internal readonly Snapshot Source = source;
        internal readonly double Delay = delay;
        internal readonly WriteableBitmap Bitmap = bitmap;
        internal readonly int[] Heads = heads;
        internal readonly int[] Next = next;
        internal int LastBucket = -1;

        internal void Advance(double time)
        {
            int target = Math.Min(Buckets - 1, (int)Math.Floor((time - Delay) * (Buckets - 1) / Dissolve));
            if (target <= LastBucket) return;

            int left = Source.Width, right = -1;
            for (int b = LastBucket + 1; b <= target; b++)
            {
                for (int pixel = Heads[b]; pixel != -1; pixel = Next[pixel])
                {
                    Source.Pixels[pixel] = 0;
                    int x = pixel % Source.Width;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                }
            }
            LastBucket = target;
            if (right >= left && target != Buckets - 1)
            {
                // Source stride stays constant. Update just the columns visited
                // by the moving dissolution front, in one compositor upload.
                Bitmap.WritePixels(new Int32Rect(left, 0, right - left + 1, Source.Height),
                    Source.Pixels, Source.Width * 4, left, 0);
            }
        }
    }

    private Row[] _rows = [];
    private Grain[] _grains = [];
    private readonly List<(FrameworkElement Visual, double Opacity)> _masked = [];
    private TaskCompletionSource<bool>? _stop;
    private Rect _viewport;
    private RectangleGeometry? _clip;
    private double _seconds;
    private int _grainStep;

    internal List<Snapshot> Capture(IEnumerable<FrameworkElement> elements, Rect viewport)
    {
        var result = new List<Snapshot>();
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int used = 0;
        foreach (var element in elements)
        {
            if (result.Count == MaxRows) break;
            var bounds = BoundsOf(element);
            if (bounds.IsEmpty || !bounds.IntersectsWith(viewport)) continue;
            // Limit sampling to the visible rows; keep native DPI within the
            // bitmap budget, and scale only unusually large/high-DPI viewports.
            double cap = Math.Min(1, Math.Sqrt(140_000.0 /
                (bounds.Width * bounds.Height * dpi.DpiScaleX * dpi.DpiScaleY)));
            double dx = dpi.DpiScaleX * cap, dy = dpi.DpiScaleY * cap;
            int width = (int)Math.Ceiling(bounds.Width * dx);
            int height = (int)Math.Ceiling(bounds.Height * dy);
            if (width < 1 || height < 1 || used + width * height > MaxPixels) continue;
            var bitmap = new RenderTargetBitmap(width, height, dx * 96, dy * 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            var local = new Rect(0, 0, bounds.Width, bounds.Height);
            using (var dc = visual.RenderOpen())
            {
                var offset = VisualTreeHelper.GetOffset(element);
                var brush = new VisualBrush(element)
                {
                    Viewbox = new Rect(offset.X, offset.Y, bounds.Width, bounds.Height),
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewport = local, ViewportUnits = BrushMappingMode.Absolute,
                    Stretch = Stretch.Fill, AutoLayoutContent = false
                };
                dc.DrawRectangle(brush, null, local);
            }
            bitmap.Render(visual);
            var pixels = new int[width * height];
            bitmap.CopyPixels(pixels, width * 4, 0);
            if (!pixels.Any(static p => (uint)p >> 24 > 32)) continue;
            result.Add(new(element, bounds, width, height, dx, dy, pixels));
            used += pixels.Length;
        }
        return result;
    }

    internal Rect BoundsOf(FrameworkElement element)
    {
        if (!element.IsVisible || element.ActualWidth < 1 || element.ActualHeight < 1
            || PresentationSource.FromVisual(element) != PresentationSource.FromVisual(this)) return Rect.Empty;
        return element.TransformToVisual(this).TransformBounds(new Rect(element.RenderSize));
    }

    internal static bool SamePosition(Rect a, Rect b) => !a.IsEmpty && !b.IsEmpty
        && Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1
        && Math.Abs(a.Width - b.Width) < 1 && Math.Abs(a.Height - b.Height) < 1;

    internal FrameStats? LastFrameMetrics { get; private set; }

    internal void ResetFrameMetrics() => LastFrameMetrics = null;

    internal void Cancel()
    {
        _stop?.TrySetResult(false);
        _rows = [];
        _grains = [];
        _clip = null;
        InvalidateVisual();
        ReleaseMaskedRows();
    }

    internal void ReleaseMaskedRows()
    {
        foreach (var (visual, opacity) in _masked)
            visual.SetCurrentValue(OpacityProperty, opacity);
        _masked.Clear();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Cancel();
    }

    internal async Task<FrameStats?> PlayAsync(List<Snapshot> snapshots, Rect viewport, Action? onForegroundGone = null)
    {
        if (snapshots.Count == 0 || !IsVisible || !SystemParameters.ClientAreaAnimation) return null;
        Cancel();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _stop = completion;
        _viewport = viewport;
        _clip = new RectangleGeometry(_viewport);
        _clip.Freeze();
        bool lowerTier = (RenderCapability.Tier >> 16) < 2;
        _grainStep = 1;
        _seconds = 0;

        // Interleave rows while bounding the total playback time at high counts.
        double cascade = snapshots.Count > 1 ? Math.Min(.052, .44 / (snapshots.Count - 1)) : 0;
        int perRow = Math.Clamp((lowerTier ? 2600 : 5100) / snapshots.Count, 120, 850);
        var rng = new Random(2421);
        var palette = new Dictionary<int, Ink>();
        var grains = new List<Grain>(snapshots.Count * perRow);
        var rows = new List<Row>(snapshots.Count);
        for (int i = 0; i < snapshots.Count; i++)
        {
            var s = snapshots[i];
            double delay = cascade * i;
            var row = Prepare(s, delay, perRow, rng, palette, grains);
            rows.Add(row);
            _masked.Add((s.Visual, s.Visual.Opacity));
            s.Visual.SetCurrentValue(OpacityProperty, 0.0);
        }
        _rows = rows.ToArray();
        _grains = grains.ToArray();

        var clock = Stopwatch.StartNew();
        var frameTimes = new List<double>(160);
        double previousMs = 0;
        var previousFrame = TimeSpan.MinValue;
        int slowStreak = 0;
        double duration = cascade * (snapshots.Count - 1) + .84;
        bool foregroundGoneSignaled = false;
        void Tick(object? sender, EventArgs e)
        {
            if (e is not RenderingEventArgs args || args.RenderingTime == previousFrame) return;
            previousFrame = args.RenderingTime;

            double now = clock.Elapsed.TotalMilliseconds;
            _seconds = now / 1000;
            if (previousMs > 0)
            {
                double interval = now - previousMs;
                frameTimes.Add(interval);
                slowStreak = interval > 24 ? slowStreak + 1 : 0;
                if (slowStreak >= 3) _grainStep = 2;
            }
            previousMs = now;
            if (completion.Task.IsCompleted) return;
            if (!IsVisible || !SystemParameters.ClientAreaAnimation)
            {
                completion.TrySetResult(false);
                return;
            }
            try
            {
                foreach (var row in _rows) row.Advance(_seconds);
            }
            catch (InvalidOperationException)
            {
                completion.TrySetResult(false);
                return;
            }
            InvalidateVisual();
            if (!foregroundGoneSignaled && _rows.Length > 0 && _rows[^1].LastBucket == Buckets - 1)
            {
                foregroundGoneSignaled = true;
                onForegroundGone?.Invoke();
            }
            if (_seconds >= duration) completion.TrySetResult(true);
        }

        bool finished = false;
        InvalidateVisual();
        CompositionTarget.Rendering += Tick;
        try
        {
            finished = await completion.Task.WaitAsync(TimeSpan.FromMilliseconds(1600));
        }
        catch (TimeoutException) { /* A hidden/minimized window may stop presenting frames. */ }
        finally
        {
            CompositionTarget.Rendering -= Tick;
            _stop = null;
            _rows = [];
            _grains = [];
            _clip = null;
            InvalidateVisual();
            // A normal completion stays masked until the actual scanned list
            // is committed, so no dissolved row can flash back for one frame.
            if (!finished) ReleaseMaskedRows();
        }

        if (!finished || frameTimes.Count == 0) return null;
        frameTimes.Sort();
        return LastFrameMetrics = new(snapshots.Count, grains.Count, frameTimes.Count, clock.Elapsed.TotalMilliseconds,
            frameTimes.Average(), frameTimes[(int)Math.Ceiling(frameTimes.Count * .95) - 1],
            frameTimes[^1], lowerTier || _grainStep != 1);
    }

    private static Row Prepare(Snapshot s, double delay, int grainBudget, Random rng,
        Dictionary<int, Ink> palette, List<Grain> grains)
    {
        var bitmap = new WriteableBitmap(s.Width, s.Height, s.DpiX * 96, s.DpiY * 96, PixelFormats.Pbgra32, null);
        bitmap.WritePixels(new Int32Rect(0, 0, s.Width, s.Height), s.Pixels, s.Width * 4, 0);
        var heads = new int[Buckets];
        Array.Fill(heads, -1);
        var next = new int[s.Pixels.Length];

        // A coherent, rippled front shears through glyphs. Fine seeded noise
        // breaks up a hard edge, but never masks untouched portions of the text.
        double seed = rng.NextDouble() * 6.28;
        var xNoise = new double[s.Width];
        var yNoise = new double[s.Height];
        for (int x = 0; x < xNoise.Length; x++)
            xNoise[x] = Math.Sin(x * .072 / s.DpiX + seed) * .056
                + Math.Sin(x * .021 / s.DpiX + seed * 1.7) * .033;
        for (int y = 0; y < yNoise.Length; y++)
            yNoise[y] = Math.Cos(y * .23 / s.DpiY + seed) * .061
                + Math.Sin(y * .55 / s.DpiY - seed) * .025;

        // Stratified pixel sampling: one source pixel in each small occupied
        // tile. Each sampled grain is born on the frame its own pixel leaves.
        int tile = Math.Max(2, (int)Math.Round(3 * s.DpiX));
        int tilesX = (s.Width + tile - 1) / tile;
        var chosen = new int[tilesX * ((s.Height + tile - 1) / tile)];
        var rank = new byte[chosen.Length];
        Array.Fill(chosen, -1);
        for (int y = 0, i = 0; y < s.Height; y++)
        {
            for (int x = 0; x < s.Width; x++, i++)
            {
                int alpha = (int)((uint)s.Pixels[i] >> 24);
                if (alpha == 0) continue;
                uint salt = unchecked((uint)i * 0x9E3779B9u + 0x85EBCA6Bu);
                salt = (salt ^ (salt >> 16)) * 0x7FEB352Du;
                double fine = ((salt >> 23) & 255) / 255.0 - .5;
                double front = .105 + .77 * x / Math.Max(1, s.Width - 1)
                    + xNoise[x] + yNoise[y] + fine * .081;
                int bucket = Math.Clamp((int)Math.Round(front * (Buckets - 1)), 0, Buckets - 1);
                next[i] = heads[bucket];
                heads[bucket] = i;

                if (alpha < 55) continue;
                int cell = (y / tile) * tilesX + x / tile;
                byte score = (byte)((alpha + ((salt >> 10) & 255)) >> 1);
                if (chosen[cell] < 0 || score > rank[cell])
                {
                    chosen[cell] = i;
                    rank[cell] = score;
                }
            }
        }

        var candidates = new List<(int Pixel, int Bucket)>();
        // Determine the birth bucket of only representative sampled pixels.
        // Iterate lists in time order but shuffle before enforcing the budget
        // to preserve particle density at both ends of long rows.
        for (int b = 0; b < Buckets; b++)
        {
            for (int pixel = heads[b]; pixel != -1; pixel = next[pixel])
            {
                int cell = ((pixel / s.Width) / tile) * tilesX + (pixel % s.Width) / tile;
                if (chosen[cell] == pixel) candidates.Add((pixel, b));
            }
        }
        for (int i = 0; i < Math.Min(grainBudget, candidates.Count); i++)
        {
            int j = rng.Next(i, candidates.Count);
            (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
            var (p, b) = candidates[i];
            int value = s.Pixels[p];
            int alpha = (int)((uint)value >> 24);
            byte Channel(int shift) => (byte)(Math.Clamp(((value >> shift) & 255) * 255 / alpha, 0, 255) & 0xF8);
            byte r = Channel(16), g = Channel(8), bl = Channel(0);
            int key = (r << 16) | (g << 8) | bl;
            if (!palette.TryGetValue(key, out var ink))
                palette.Add(key, ink = new Ink(Color.FromRgb(r, g, bl)));

            double x = s.Bounds.X + (p % s.Width + .5) / s.DpiX;
            double y = s.Bounds.Y + (p / s.Width + .5) / s.DpiY;
            // Vary the wind without a uniform spray; most travel ends close
            // to the glyph while a few light grains drift a little further.
            grains.Add(new(x, y, delay + Dissolve * b / (Buckets - 1),
                .24 + .25 * rng.NextDouble(), .8 + 1.6 * Math.Pow(rng.NextDouble(), 1.65),
                -6 + 41 * rng.NextDouble(), 8 + 30 * rng.NextDouble(), 1 + 5 * rng.NextDouble(),
                6.28 * rng.NextDouble(), ink));
        }
        return new(s, delay, bitmap, heads, next);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_clip == null) return;
        dc.PushClip(_clip);
        foreach (var row in _rows)
        {
            if (row.LastBucket != Buckets - 1)
                dc.DrawImage(row.Bitmap, row.Source.Bounds);
        }
        for (int i = 0; i < _grains.Length; i += _grainStep)
        {
            ref readonly var p = ref _grains[i];
            double t = (_seconds - p.Birth) / p.Life;
            if (t < 0 || t >= 1) continue;
            double ease = t * (2 - t);
            double curl = Math.Sin(p.Phase + t * 6) * p.Curl * t;
            double x = p.X + ease * p.Vx + curl;
            double y = p.Y - ease * p.Vy + Math.Cos(p.Phase + t * 5) * p.Curl * t;
            double size = p.Size * (1 - t * .72);
            int alpha = Math.Clamp((int)(15 * Math.Pow(1 - t, 1.6)), 0, 15);
            dc.DrawRectangle(p.Color.Brush(alpha), null,
                new Rect(x - size * .5, y - size * .5, size, size * (1 - .26 * Math.Abs(curl / p.Curl))));
        }
        dc.Pop();
    }
}
