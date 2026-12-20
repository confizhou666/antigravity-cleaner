using System.Windows;
using System.Windows.Media;

namespace AntigravityCleaner.Ui;

public static class ThemeManager
{
    private static readonly Uri LightThemeUri = new("Ui/LightTheme.xaml", UriKind.Relative);
    private static readonly Uri DarkThemeUri = new("Ui/DarkTheme.xaml", UriKind.Relative);

    // Lazily cached theme dictionaries so theme toggles swap instantaneously without re-parsing BAML
    private static ResourceDictionary? _lightThemeDict;
    private static ResourceDictionary? _darkThemeDict;

    // Cached frozen brushes derived strictly from the active theme palette (zero extra hues)
    private static DrawingBrush? _lightVaultHatch;
    private static DrawingBrush? _darkVaultHatch;
    private static SolidColorBrush? _lightInkOutline30;
    private static SolidColorBrush? _darkInkOutline30;

    public static bool IsDark { get; private set; }

    public static void ApplyTheme(bool isDark, Window? window = null)
    {
        IsDark = isDark;
        var app = System.Windows.Application.Current;
        if (app != null)
        {
            var merged = app.Resources.MergedDictionaries;
            var newDict = GetOrLoadThemeDictionary(isDark);

            int existingIdx = -1;
            for (int i = 0; i < merged.Count; i++)
            {
                if (ReferenceEquals(merged[i], newDict))
                {
                    existingIdx = i;
                    break;
                }
                var src = merged[i].Source?.OriginalString;
                if (src != null && (src.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
                                    || src.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)))
                {
                    existingIdx = i;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                if (!ReferenceEquals(merged[existingIdx], newDict))
                    merged[existingIdx] = newDict;
            }
            else
            {
                merged.Insert(0, newDict);
            }
        }

        if (window != null)
            WindowEffects.Apply(window, isDark);
    }

    public static SolidColorBrush GetThemeBrush(string key, bool isDark)
    {
        var dict = GetOrLoadThemeDictionary(isDark);
        return (SolidColorBrush)dict[key];
    }

    public static Color GetThemeColor(string key, bool isDark)
        => GetThemeBrush(key, isDark).Color;

    /// <summary>
    /// Frozen 30% opacity Ink brush for unselected (hollow outline) blocks per DESIGN.md §1.
    /// </summary>
    public static SolidColorBrush CreateInkOutlineBrush(bool isDark)
    {
        ref SolidColorBrush? slot = ref (isDark ? ref _darkInkOutline30 : ref _lightInkOutline30);
        if (slot != null)
            return slot;

        var inkColor = GetThemeColor("Ink", isDark);
        var brush = new SolidColorBrush(inkColor) { Opacity = 0.30 };
        brush.Freeze();
        slot = brush;
        return brush;
    }

    /// <summary>
    /// Protected block fill per DESIGN.md §1:
    /// Low-glare protected area with a diagonal hatch in both themes.
    /// </summary>
    public static DrawingBrush CreateVaultHatchBrush(bool isDark)
    {
        ref DrawingBrush? slot = ref (isDark ? ref _darkVaultHatch : ref _lightVaultHatch);
        if (slot != null)
            return slot;

        var fill = new SolidColorBrush(isDark ? Color.FromRgb(0x14, 0x14, 0x17) : Color.FromRgb(0xEB, 0xE9, 0xE4));
        var bgLineBrush = new SolidColorBrush(isDark ? Color.FromRgb(0x1E, 0x1E, 0x24) : Color.FromRgb(0xDF, 0xDC, 0xD5));
        bgLineBrush.Freeze();

        // Tile side s = 6 * sqrt(2) gives exact 6px perpendicular spacing between 45-degree lines
        double s = 6.0 * Math.Sqrt(2.0);

        var rectGeom = new RectangleGeometry(new Rect(0, 0, s, s));
        rectGeom.Freeze();

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(fill, null, rectGeom));

        var pen = new Pen(bgLineBrush, 1.0);
        pen.Freeze();

        // Extend lines past tile bounds so anti-aliased ends tile with zero seam artifacts
        var lines = new GeometryGroup();
        lines.Children.Add(new LineGeometry(new Point(-s, 2.0 * s), new Point(2.0 * s, -s)));
        lines.Children.Add(new LineGeometry(new Point(-s, s), new Point(s, -s)));
        lines.Children.Add(new LineGeometry(new Point(0, 2.0 * s), new Point(2.0 * s, 0)));
        lines.Freeze();

        group.Children.Add(new GeometryDrawing(null, pen, lines));
        group.Freeze();

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, s, s),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, s, s),
            ViewboxUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        slot = brush;
        return brush;
    }

    private static ResourceDictionary GetOrLoadThemeDictionary(bool isDark)
    {
        ref ResourceDictionary? slot = ref (isDark ? ref _darkThemeDict : ref _lightThemeDict);
        if (slot != null)
            return slot;

        var dict = new ResourceDictionary { Source = isDark ? DarkThemeUri : LightThemeUri };
        foreach (var val in dict.Values)
        {
            if (val is Freezable f && f.CanFreeze && !f.IsFrozen)
                f.Freeze();
        }
        slot = dict;
        return dict;
    }
}
