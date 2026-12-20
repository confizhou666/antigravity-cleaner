using System.Diagnostics;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Media;

namespace AntigravityCleaner.Ui;

// A single drawing surface, no per-particle controls or clocks.
public sealed class ParticleLayer : FrameworkElement
{
    private readonly record struct Grain(double X, double Y, double Birth, double Life, double Size,
        double Vx, double Vy, double Phase);
    private readonly List<Grain> _grains = [];
    private readonly Brush[] _inks = new Brush[16];
    private double _seconds;

    public async Task DissolveAsync(IEnumerable<Border> targets, Action<double> update)
    {
        var ranges = targets.Where(b => b.ActualWidth > 0 && b.ActualHeight > 0)
            .Select(b => (Block: b, Origin: b.TranslatePoint(new Point(), this),
                Width: b.ActualWidth, Height: b.ActualHeight, Clip: new RectangleGeometry())).ToArray();
        if (ranges.Length == 0) return;

        var color = ((SolidColorBrush)FindResource("Accent")).Color;
        for (int i = 0; i < _inks.Length; i++)
        {
            var brush = new SolidColorBrush(color) { Opacity = (i + 1) / 16.0 };
            brush.Freeze();
            _inks[i] = brush;
        }
        const int maxGrains = 1800;
        double area = ranges.Sum(b => b.Width * b.Height);
        int budget = Math.Clamp((int)(area / 28), ranges.Length * 12, maxGrains);
        var rng = new Random(37);
        foreach (var b in ranges)
        {
            int count = 12 + (int)((budget - ranges.Length * 12) * b.Width * b.Height / area);
            for (int i = 0; i < count; i++)
            {
                double u = rng.NextDouble(), v = rng.NextDouble();
                _grains.Add(new(b.Origin.X + b.Width * u, b.Origin.Y + b.Height * v,
                    (1 - u) * .43 + rng.NextDouble() * .025, .23 + rng.NextDouble() * .21,
                    1 + 3 * rng.NextDouble(), 10 + 42 * rng.NextDouble(), 10 + 46 * rng.NextDouble(), 6.28 * rng.NextDouble()));
            }
            b.Block.Clip = b.Clip;
        }

        var timer = Stopwatch.StartNew();
        int lastPercent = -1;
        void Tick(object? sender, EventArgs e)
        {
            _seconds = timer.Elapsed.TotalSeconds;
            double progress = Math.Min(1, _seconds / .43);
            foreach (var b in ranges)
                b.Clip.Rect = new Rect(0, 0, b.Width * (1 - progress), b.Height);
            int percent = (int)(progress * 100);
            if (percent != lastPercent)
            {
                update(progress);
                lastPercent = percent;
            }
            InvalidateVisual();
        }

        CompositionTarget.Rendering += Tick;
        try { await Task.Delay(900); }
        finally
        {
            CompositionTarget.Rendering -= Tick;
            foreach (var b in ranges) b.Block.Clip = Geometry.Empty;
            _grains.Clear();
            if (lastPercent < 100) update(1);
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        foreach (var p in _grains)
        {
            double age = (_seconds - p.Birth) / p.Life;
            if (age < 0 || age >= 1) continue;
            double k = 1 - Math.Exp(-2.4 * age);
            double x = p.X + k * p.Vx + age * 4 * Math.Sin(age * 6 + p.Phase);
            double y = p.Y - age * p.Vy + age * 3 * Math.Cos(age * 5 + p.Phase);
            double edge = p.Size * (1 - age * .75);
            dc.DrawRectangle(_inks[(int)((1 - age) * 15)], null, new Rect(x,y,edge,edge));
        }
    }
}
