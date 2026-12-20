using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using static AntigravityCleaner.Ui.UiText;

namespace AntigravityCleaner.Ui;

public sealed class ManifestRowVm : INotifyPropertyChanged
{
    private bool _isBarHovered;
    private bool _suppressModelNotifications;

    public ManifestRowVm(CategoryRowView model)
    {
        Model = model;

        Model.PropertyChanged += (_, e) =>
        {
            if (_suppressModelNotifications) return;

            if (e.PropertyName is nameof(CategoryRowView.SizeBytes)
                or nameof(CategoryRowView.ItemCount)
                or nameof(CategoryRowView.FileCount)
                or nameof(CategoryRowView.ConvCount))
            {
                OnPropertyChanged(nameof(HasBytes));
                OnPropertyChanged(nameof(CompactBadge));
                OnPropertyChanged(nameof(FormattedSize));
                OnPropertyChanged(nameof(CountSummary));
            }
            else if (e.PropertyName is nameof(CategoryRowView.ShortName) or nameof(CategoryRowView.Name))
            {
                OnPropertyChanged(nameof(DisplayShortName));
                OnPropertyChanged(nameof(FullName));
            }
            else if (e.PropertyName == nameof(CategoryRowView.IsFocused))
            {
                OnPropertyChanged(nameof(IsFocused));
            }
            else if (e.PropertyName == nameof(CategoryRowView.IsSelected))
            {
                OnPropertyChanged(nameof(IsSelected));
            }
        };
    }

    public CategoryRowView Model { get; }
    public CleanupCategory Category => Model.Category;
    public string RowAutomationId => $"ManifestRow_{Model.Category}";
    public bool IsOptIn => Model.IsOptIn;
    public bool ShowReuseControl => Model.ShowReuseControl;
    public string FullName => Model.Name;
    public string Subtitle => Model.Subtitle;
    public string FormattedSize => Model.FormattedSize;
    public string CountSummary => Model.CountSummary;
    public bool HasBytes => Model.SizeBytes > 0 || Model.ItemCount > 0;

    public string DisplayShortName =>
        !string.IsNullOrWhiteSpace(Model.ShortName) ? Model.ShortName : Model.Name;

    public string CompactBadge =>
        !string.IsNullOrWhiteSpace(Model.BadgeText) ? Model.BadgeText : Model.CountSummary;

    /// <summary>
    /// Batches all scan metric updates into minimal PropertyChanged notifications.
    /// </summary>
    public void UpdateMetrics(long sizeBytes, int itemCount, int fileCount, int convCount)
    {
        bool prevHasBytes = HasBytes;
        bool metricsChanged = Model.SizeBytes != sizeBytes
                              || Model.ItemCount != itemCount
                              || Model.FileCount != fileCount
                              || Model.ConvCount != convCount;

        if (!metricsChanged)
            return;

        _suppressModelNotifications = true;
        try
        {
            if (Model.SizeBytes != sizeBytes) Model.SizeBytes = sizeBytes;
            if (Model.ItemCount != itemCount) Model.ItemCount = itemCount;
            if (Model.FileCount != fileCount) Model.FileCount = fileCount;
            if (Model.ConvCount != convCount) Model.ConvCount = convCount;
        }
        finally
        {
            _suppressModelNotifications = false;
        }

        if (prevHasBytes != HasBytes)
            OnPropertyChanged(nameof(HasBytes));
        OnPropertyChanged(nameof(CompactBadge));
        OnPropertyChanged(nameof(FormattedSize));
        OnPropertyChanged(nameof(CountSummary));
    }

    public void UpdateLabels(string name, string subtitle)
    {
        Model.Name = Model.ShortName = name;
        Model.Subtitle = subtitle;
        OnPropertyChanged(null);
    }

    public bool IsSelected
    {
        get => Model.IsSelected;
        set
        {
            if (Model.IsSelected != value)
                Model.IsSelected = value;
        }
    }

    public bool IsFocused
    {
        get => Model.IsFocused;
        set
        {
            if (Model.IsFocused != value)
                Model.IsFocused = value;
        }
    }

    public bool IsBarHovered
    {
        get => _isBarHovered;
        set
        {
            if (_isBarHovered != value)
            {
                _isBarHovered = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public sealed class InspectorActionVm
{
    private static readonly Regex SuffixRegex = new(
        @"\s*\((brain工作区|worktree|annotation|presence锁)\)$",
        RegexOptions.Compiled);

    private static readonly Regex WorkflowSubRegex = new(
        @"^Workflow 子智能体\[([^\]]+)\]\s*\(复用(\d+)次\)$",
        RegexOptions.Compiled);

    private static readonly Regex ActiveSubRegex = new(
        @"^未归档会话\(([0-9a-fA-F]+)\)的(\d+)复用子智能体\[([^\]]+)\]$",
        RegexOptions.Compiled);

    private static readonly Regex ArchivedSubRegex = new(
        @"^已归档主会话\(([0-9a-fA-F]+)\)的子智能体\[([^\]]+)\]$",
        RegexOptions.Compiled);

    private static readonly Regex ArchivedMainRegex = new(
        @"^已归档主会话:\s*(.+)$",
        RegexOptions.Compiled);

    private static readonly Regex GlobalScratchRegex = new(
        @"^顶层默认 scratch \(([^)]+)\)$",
        RegexOptions.Compiled);

    private static readonly Regex ActiveScratchRegex = new(
        @"^未归档主会话\(([0-9a-fA-F]+)\)的 scratch 临时目录$",
        RegexOptions.Compiled);

    private string? _displayTitle;
    private string? _displayMeta;

    public required CleanupAction Action { get; init; }
    public required string CategoryShortName { get; init; }
    public required bool ShowOfflineLock { get; init; }

    public string Reason => IsEnglish ? DisplayTitle + DisplayMetaInline : Action.Reason;
    public string DisplayTitle { get { EnsureFormatted(); return _displayTitle!; } }
    public string DisplayMeta { get { EnsureFormatted(); return _displayMeta!; } }
    public string DisplayMetaInline => string.IsNullOrEmpty(DisplayMeta) ? "" : $"  {DisplayMeta}";
    public string FormattedSize => Action.FormattedSize;
    public string DisplayPath
    {
        get
        {
            if (Action.ConvId == null || Action.TargetPath is not string path) return string.IsNullOrEmpty(Action.TargetPath) ? Localize(Action.DisplayPath) : Action.DisplayPath;
            string label = System.IO.Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".db" => Get("ChatDb"), ".db-wal" => Get("Wal"), ".db-shm" => Get("Shm"),
                ".pbtxt" => Get("Annotation"), ".lock" => Get("Presence"),
                _ when Action.Category == CleanupCategory.OptInActiveScratch => Get("ScratchFolder"),
                _ when path.Contains("worktrees", StringComparison.OrdinalIgnoreCase) => Get("EmptyFolder"),
                _ => Get("Workspace")
            };
            return label;
        }
    }
    public string? TargetPath => Action.TargetPath;
    public string? ConvId => Action.ConvId;
    public long SizeBytes => Action.SizeBytes;
    public bool CanWhitelist => !string.IsNullOrWhiteSpace(Action.ConvId);
    public bool CanLocate => !string.IsNullOrWhiteSpace(Action.TargetPath) && Action.Kind != ActionKind.DbRows;
    public string ShortConvId => string.IsNullOrWhiteSpace(Action.ConvId)
        ? ""
        : Action.ConvId.Length > 8 ? Action.ConvId[..8] : Action.ConvId;

    private void EnsureFormatted()
    {
        if (_displayTitle != null) return;
        (_displayTitle, _displayMeta) = FormatReason(Action.Reason);
    }

    public static (string Title, string Meta) FormatReason(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ("", "");

        string core = raw.Trim();
        string artifact = "";
        var sm = SuffixRegex.Match(core);
        if (sm.Success)
        {
            artifact = sm.Groups[1].Value switch
            {
                "brain工作区" => Get("WorkFolder"),
                "worktree" => Get("Worktree"),
                "annotation" => Get("Annotation"),
                "presence锁" => Get("Presence"),
                var other => other
            };
            core = core[..sm.Index].TrimEnd();
        }

        static string JoinMeta(string a, string b) =>
            string.IsNullOrEmpty(b) ? a : $"{a} · {b}";

        var m1 = WorkflowSubRegex.Match(core);
        if (m1.Success)
        {
            string name = m1.Groups[1].Value.Trim();
            string reuse = m1.Groups[2].Value;
            if (!string.IsNullOrEmpty(name))
                return (name, JoinMeta(Format("Reuse", reuse), artifact));
        }

        var m2 = ActiveSubRegex.Match(core);
        if (m2.Success)
        {
            string name = m2.Groups[3].Value.Trim();
            string reuse = m2.Groups[2].Value;
            if (!string.IsNullOrEmpty(name))
                return (name, JoinMeta(Format("Reuse", reuse), artifact));
        }

        var m3 = ArchivedSubRegex.Match(core);
        if (m3.Success)
        {
            string name = m3.Groups[2].Value.Trim();
            if (!string.IsNullOrEmpty(name))
                return (name, JoinMeta(Get("ArchivedSub"), artifact));
        }

        var m4 = ArchivedMainRegex.Match(core);
        if (m4.Success)
        {
            string title = m4.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(title))
                return (title, JoinMeta(Get("ArchivedChat"), artifact));
        }

        var m5 = GlobalScratchRegex.Match(core);
        if (m5.Success)
        {
            string name = m5.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(name))
                return (name, Get("OtherTemp"));
        }

        var m6 = ActiveScratchRegex.Match(core);
        if (m6.Success)
        {
            return (Get("Scratch"), Get("MayContain"));
        }

        return IsEnglish ? (LocalizeActionReason(core), artifact) : (raw, "");
    }
}

public sealed class VaultTagVm
{
    public required string Text { get; init; }
    public bool IsPrimary { get; init; }
}

public sealed class VaultItemVm
{
    public required string ShortId { get; init; }
    public required string FullId { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public required long SizeBytes { get; init; }
    public required bool IsWhitelisted { get; init; }
    public required bool IsStandalonePrefix { get; init; }
    public required List<VaultTagVm> Tags { get; init; }

    public string FormattedSize => SizeBytes > 0 ? Formatters.FormatSize(SizeBytes) : "";
    public string MetaLine => string.IsNullOrWhiteSpace(Detail) ? Get("Hover") : Detail;
    public string WhitelistButtonText => IsWhitelisted ? Get("RemoveRule") : Get("Always");
    public string WhitelistTooltip => IsWhitelisted
        ? Get("RemoveTip")
        : Get("SaveTip");
}
