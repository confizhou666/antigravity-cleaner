using System.ComponentModel;
using System.Runtime.CompilerServices;

using static AntigravityCleaner.Ui.UiText;

namespace AntigravityCleaner;

public sealed class CategoryRowView : INotifyPropertyChanged
{
    private string _name = "";
    private string _shortName = "";
    private string _swatchHex = "#0F766E";
    private bool _isSelected;
    private bool _isFocused;
    private long _sizeBytes;
    private int _itemCount;
    private int _fileCount;
    private int _convCount;
    private double _shareRatio;

    public required CleanupCategory Category { get; init; }
    public required string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); } }
    }
    public string ShortName
    {
        get => _shortName;
        set { if (_shortName != value) { _shortName = value; OnPropertyChanged(); } }
    }
    public required string Subtitle { get; set; }
    public required string SwatchHex
    {
        get => _swatchHex;
        set
        {
            if (_swatchHex != value)
            {
                _swatchHex = value;
                _swatchBrush = null;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SwatchBrush));
            }
        }
    }
    private System.Windows.Media.SolidColorBrush? _swatchBrush;
    public System.Windows.Media.SolidColorBrush SwatchBrush
    {
        get
        {
            if (_swatchBrush == null)
            {
                var brush = new System.Windows.Media.SolidColorBrush(
                    (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(_swatchHex));
                brush.Freeze();
                _swatchBrush = brush;
            }
            return _swatchBrush;
        }
    }
    public bool IsOptIn { get; init; }
    public bool ShowReuseControl { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsFocused
    {
        get => _isFocused;
        set
        {
            if (_isFocused != value)
            {
                _isFocused = value;
                OnPropertyChanged();
            }
        }
    }

    public long SizeBytes
    {
        get => _sizeBytes;
        set
        {
            _sizeBytes = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FormattedSize));
            OnPropertyChanged(nameof(BadgeText));
        }
    }

    public int ItemCount
    {
        get => _itemCount;
        set
        {
            _itemCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CountSummary));
            OnPropertyChanged(nameof(BadgeText));
        }
    }

    public int FileCount
    {
        get => _fileCount;
        set
        {
            _fileCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CountSummary));
            OnPropertyChanged(nameof(BadgeText));
        }
    }

    public int ConvCount
    {
        get => _convCount;
        set
        {
            _convCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CountSummary));
            OnPropertyChanged(nameof(BadgeText));
        }
    }

    public double ShareRatio
    {
        get => _shareRatio;
        set { _shareRatio = value; OnPropertyChanged(); }
    }

    public string FormattedSize => Formatters.FormatSize(SizeBytes);
    public string CountSummary =>
        Category == CleanupCategory.SqliteVacuum
            ? Format("IndexRows", FileCount)
            : ConvCount > 0
                ? Format("ChatFiles", ConvCount, FileCount)
                : Format("ItemFiles", ItemCount, FileCount);

    public string BadgeText =>
        Category == CleanupCategory.SqliteVacuum
            ? (FileCount > 0
                ? Format("Rows", Formatters.FormatCompactCount(FileCount))
                : SizeBytes > 0 ? Get("CanCompact") : Get("NoRows"))
            : ConvCount > 0
                ? Format("Conversations", Formatters.FormatCompactCount(ConvCount))
                : FileCount > 0
                    ? Format("Files", Formatters.FormatCompactCount(FileCount))
                    : Format("Items", Formatters.FormatCompactCount(ItemCount));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
