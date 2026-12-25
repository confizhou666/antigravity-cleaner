using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AntigravityCleaner.Recovery;
using AntigravityCleaner.Ui;

using static AntigravityCleaner.Ui.UiText;

namespace AntigravityCleaner;

public partial class MainWindow : Window
{
    private readonly CleanerEngine _desktopEngine, _cliEngine;
    private CleanerEngine _engine;
    private bool IsCli => _engine == _cliEngine;
    private string ClientName => IsCli ? "AGY CLI" : Get("Client");
    private readonly UiPrefs _prefs;
    private readonly ObservableCollection<ManifestRowVm> _defaultRows = [];
    private readonly ObservableCollection<ManifestRowVm> _optInRows = [];
    private ManifestRowVm[] _allRows = [];
    private readonly Dictionary<CleanupCategory, ManifestRowVm> _rowByCategory = [];
    private readonly ManifestRowVm?[] _rowByDisplayGroup = new ManifestRowVm?[16];
    private readonly Dictionary<CleanupCategory, AnatomyBlockVisual> _anatomyBlockMap = [];
    private readonly List<AnatomyBlockVisual> _anatomyVisuals = [];
    private AnatomyBlockVisual? _vaultBlockVisual;
    private readonly Queue<string> _progressTailLines = new();
    private readonly ConcurrentQueue<string> _pendingLogLines = new();

    private readonly DispatcherTimer _processPollTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly DispatcherTimer _anatomyResizeTimer;

    private ScanResult? _lastScan;
    private ScanResult? _lastTooltipScan;
    private List<CleanupAction> _sortedScanActions = [];
    private ScheduledTaskStatus? _lastTaskStatus;
    private SchedulerState? _lastSchedulerState;
    private List<string> _liveProcesses = [];
    private bool? _wasAntigravityRunning;
    private int _isPollingProcesses;
    private IndexObserver? _observer;
    private IndexObserver? _desktopObserver;
    private IndexObserver? _cliObserver;
    private Task? _cliPrewarmTask;

    private int _idleDays = 7;
    private readonly HashSet<string> _confirmedRoots = new(StringComparer.OrdinalIgnoreCase);
    private int _taskIdleDays = 7;
    private bool _isBusy;
    private bool _isReclaimAnimating;
    private bool _cleanupWindowClosed;
    private bool _cleanupSuccessToast;
    private bool _holdPendingListForParticleTail;
    private bool _uiInitialized;
    private bool _suppressSearchRefresh;
    private bool _pendingConfirmUnlockedOnly;
    private bool _quietRefresh;
    private bool _vaultDirty;
    private bool _resetInspector;
    private InspectorActionVm?[] _inspectorItems = [];
    private VaultRow[] _lastUsers = [], _lastAgents = [];
    private string[] _lastPrefixes = [];

    // Copy mutable flags rather than retaining the engine's live row objects.
    private readonly record struct VaultRow(string Id, string ShortId, string Badge, string Title,
        string Detail, long Size, bool Whitelisted)
    {
        internal VaultRow(ProtectedConvView row) : this(row.FullId, row.ShortId, row.Badge, row.Title,
            row.Detail, row.SizeBytes, row.IsWhitelisted) { }
    }
    private int _confirmFiles;
    private long _confirmFileBytes;
    private ScanResult? _confirmedPreview;
    private readonly HashSet<CleanupCategory> _focusedCategories = [];
    private int _logLineCount;
    private double _lastAnatomyRenderedWidth;
    private int _lastRenderedSelectionMask = -1;
    private long _heroCurrentDisplayedBytes;

    // Coalesced UI progress & batched log flush state
    private int _logFlushScheduled;
    private readonly object _progressLock = new();
    private int _pendingProgDone;
    private int _pendingProgTotal;
    private string _pendingProgLabel = "";
    private int _progressFlushScheduled;

    public MainWindow() : this(null) { }

    public MainWindow(CleanerEngine? engineOverride, CleanerEngine? cliEngineOverride = null)
    {
        _engine = _desktopEngine = engineOverride ?? new CleanerEngine();
        _cliEngine = cliEngineOverride ?? _desktopEngine.CreateCliEngine();
        _prefs = UiPrefs.Load(_engine.SelfDir);
        ApplyLanguage(_prefs.Language == null && IsApplied ? IsEnglish : ResolveInitialEnglish(_prefs.Language));
        ThemeManager.ApplyTheme(_prefs.IsDarkTheme);

        InitializeComponent();
        AppVersionText.Text = "v" + CliRunner.AppVersion;
        if (cliEngineOverride == null && !Directory.Exists(_cliEngine.AgyDir))
            ProfileSwitch.Visibility = Visibility.Collapsed;
        else
            PopTaskDetailText.Text = Get("BothProfiles");

        _idleDays = Math.Clamp(_prefs.IdleDays, 1, 365);
        ReuseValueText.Text = _idleDays.ToString();
        SyncThemeToggleGlyph();
        ApplyOptInExpandedVisual();

        Resources["ManifestRowHeight"] = 60.0;
        InitCategoryRows();
        DefaultCategoriesList.ItemsSource = _defaultRows;
        OptInCategoriesList.ItemsSource = _optInRows;

        ModeRecycleRadio.IsChecked = true;
        ModePermanentRadio.IsChecked = false;
        UpdateDeleteModeHint();

        _processPollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2.5)
        };
        _processPollTimer.Tick += async (_, _) => await PollProcessStatusAsync();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5.5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBanner.Visibility = Visibility.Collapsed;
        };

        _searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RefreshInspectorPendingList();
        };

        _anatomyResizeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _anatomyResizeTimer.Tick += (_, _) =>
        {
            _anatomyResizeTimer.Stop();
            if (_lastScan == null || _isReclaimAnimating) return;
            var selectedCats = BuildSelectedCategorySet();
            RebuildAnatomyBar(selectedCats, _lastScan.ActiveProtectedTotalBytes);
        };

        SourceInitialized += (_, _) => WindowEffects.Apply(this, _prefs.IsDarkTheme);
        StateChanged += (_, _) =>
        {
            PendingAnnihilation.Cancel();
            StopCleanupPolish();
            ResetCleanupResultReveal();
            UpdateWindowMaximizedState();
        };
        DpiChanged += (_, _) =>
        {
            PendingAnnihilation.Cancel();
            StopCleanupPolish();
            ResetCleanupResultReveal();
        };
        PendingAnnihilation.IsVisibleChanged += (_, _) =>
        {
            if (!PendingAnnihilation.IsVisible) PendingAnnihilation.Cancel();
        };
        Closed += (_, _) =>
        {
            _cleanupWindowClosed = true;
            PendingAnnihilation.Cancel();
            StopCleanupPolish();
            ResetCleanupResultReveal();
            _desktopObserver?.Dispose();
            _cliObserver?.Dispose();
            _desktopObserver = _cliObserver = _observer = null;
            _processPollTimer.Stop();
            _toastTimer.Stop();
            _searchDebounceTimer.Stop();
            _anatomyResizeTimer.Stop();
        };

        _uiInitialized = true;

        Loaded += async (_, _) =>
        {
            UpdateWindowMaximizedState();
            await Dispatcher.Yield(DispatcherPriority.Render);
            if (_cleanupWindowClosed) return;
            StartObservation();
            _processPollTimer.Start();
            await Task.WhenAll(RefreshTaskStatusAsync(), RunScanAsync());
            if (!_cleanupWindowClosed && !await Task.Run(() => _engine.IsSelfDirWritable())
                && ToastBanner.Visibility != Visibility.Visible)
            {
                ShowToast(Get("ReadOnlyDirTitle"), Get("ReadOnlyDirHint"));
            }
            if (!_cleanupWindowClosed && ProfileSwitch.Visibility == Visibility.Visible)
                _cliPrewarmTask = PrewarmCliAsync();
        };
    }

    private Task PrewarmCliAsync()
    {
        var cliOpts = new CleanupOptions
        {
            IncludeDeletedTrees = true,
            IncludeSubagents = true,
            IncludeOrphans = true,
            IncludeUpdater = false,
            IncludeLegacy = false,
            IncludeCaches = false,
            IncludeVacuum = true,
            CleanActiveScratch = true,
            CleanGlobalScratch = false,
            IdleDays = _idleDays,
            UseRecycleBin = true
        };
        return Task.Run(() =>
        {
            if (_cleanupWindowClosed) return;
            try
            {
                _ = _cliEngine.Scan(cliOpts);
            }
            catch
            {
                // Best-effort warm-up only; switching falls back to a normal foreground scan.
            }
        });
    }

    private void ProfileHover(object sender, MouseEventArgs e)
    {
        var button = (RadioButton)sender;
        if (button.IsChecked == true) return;
        var from = button.ReadLocalValue(ForegroundProperty) is SolidColorBrush current
            ? current.Color : ThemeManager.GetThemeColor(button.IsMouseOver ? "Ink2" : "Ink", ThemeManager.IsDark);
        var to = ThemeManager.GetThemeColor(button.IsMouseOver ? "Ink" : "Ink2", ThemeManager.IsDark);
        var brush = new SolidColorBrush(to);
        button.Foreground = brush;
        var fade = new ColorAnimation(from, to, TimeSpan.FromMilliseconds(120));
        fade.Completed += (_, _) =>
        {
            if (ReferenceEquals(button.Foreground, brush)) button.ClearValue(ForegroundProperty);
        };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, fade);
    }

    private async void Profile_Click(object sender, RoutedEventArgs e)
        => await SwitchProfileAsync(sender == CliProfile ? _cliEngine : _desktopEngine);

    private async Task SwitchProfileAsync(CleanerEngine next)
    {
        if (next == _engine || _isBusy || _isReclaimAnimating || !ProfileSwitch.IsEnabled) return;
        _engine = next;
        CliProfile.IsChecked = IsCli;
        DesktopProfile.IsChecked = !IsCli;
        _confirmedPreview = _reviewScan = null;
        _reviewedMarkerDigest = null;
        _confirmedRoots.Clear();
        _reviewDeferred.Clear();
        _searchDebounceTimer.Stop();
        if (!string.IsNullOrEmpty(SearchTextBox.Text))
        {
            _suppressSearchRefresh = true;
            try { SearchTextBox.Clear(); }
            finally { _suppressSearchRefresh = false; }
        }
        SearchClearBtn.Visibility = Visibility.Collapsed;
        _focusedCategories.Clear();
        OfflineRunningNotice.Visibility = FilterStatusStrip.Visibility = InspectInterruptedBtn.Visibility = Visibility.Collapsed;
        ToastBanner.Visibility = DbErrorBanner.Visibility = MissingBtn.Visibility = Visibility.Collapsed;
        ReviewLogBtn.Visibility = Visibility.Collapsed;
        _reviewText = null;
        ReviewHeadline.Text = Get("ReviewHint");
        ReviewDetails.Text = Get("RecycleHint");
        ReviewDetails.ToolTip = null;
        LogTextBox.Clear();
        _logLineCount = 0;
        UpdateLogBadge();
        ModeRecycleRadio.IsChecked = true;
        TabTopFiles.IsChecked = true;
        ManifestScroll.ScrollToTop();
        _defaultRows.Clear();
        _optInRows.Clear();
        _rowByCategory.Clear();
        Array.Clear(_rowByDisplayGroup);
        InitCategoryRows();
        StartObservation();

        if (IsCli && _cliPrewarmTask is { IsCompleted: false } prewarm)
        {
            try { await prewarm; }
            catch { /* Pre-warm failures fall through to RunScanAsync. */ }
            if (_cleanupWindowClosed || _engine != next || _isBusy || _isReclaimAnimating) return;
        }

        bool observerDirty = _observer is { Pending: true } or { Failed: true };
        ScanResult? fastScan = null;
        try { fastScan = _engine.ReevaluateFromSnapshot(BuildCurrentOptions(forceIncludeAllForScan: true)); }
        catch { fastScan = null; }

        if (fastScan != null)
        {
            _lastScan = fastScan;
            _liveProcesses = [.. fastScan.RunningProcesses];
            _wasAntigravityRunning = fastScan.IsAntigravityRunning;
            ApplyScanToUi();
            if (observerDirty)
                await RunScanAsync(quiet: true);
            else
                _ = PollProcessStatusAsync();
            return;
        }

        _lastScan = null;
        _liveProcesses.Clear();
        _wasAntigravityRunning = null;
        ProcessLockDot.SetResourceReference(Shape.FillProperty, "Ink3");
        ProcessLockText.Text = Format("CheckingClient", ClientName);
        ProcessLockPill.ToolTip = ObserveLabel.ToolTip = null;
        ObserveLabel.Text = "";
        TopItemsList.ItemsSource = ProtectedUsersList.ItemsSource = KeptReusedList.ItemsSource = ManualWhitelistList.ItemsSource = null;
        _inspectorItems = [];
        _sortedScanActions.Clear();
        HeroSizeText.Text = VaultSummaryText.Text = VaultSizeText.Text = "…";
        RebuildAnatomyBar([], 0);
        await RunScanAsync();
    }

    // ==================== CATEGORY INITIALIZATION ====================

    private void InitCategoryRows()
    {
        void Row(CleanupCategory category, string name, string description, bool optional = false)
        {
            if (_rowByCategory.TryGetValue(category, out var existing))
            {
                existing.UpdateLabels(name, description);
                return;
            }
            AddManifestRow(new CategoryRowView
            {
                Category = category, ShortName = name, Name = name, Subtitle = description, SwatchHex = "",
                IsSelected = !optional, IsOptIn = optional
            }, optional);
        }
        Row(CleanupCategory.DeletedTrees, Get("OrphanChats"), Get("OrphanHint"));
        Row(CleanupCategory.IdleSubagents, Get("IdleSubs"), Get("IdleSubsHint"));
        if (IsCli)
            Row(CleanupCategory.OrphansAndLocks, Get("CliLogs"), Get("CliLogsHint"));
        else
        {
            Row(CleanupCategory.SafeBrowserCaches, Get("Caches"), Get("CacheHint"));
            Row(CleanupCategory.OrphansAndLocks, Get("Leftovers"), Get("LeftoverHint"));
        }
        Row(CleanupCategory.OptInActiveScratch, Get("Scratch"), Get("ScratchHint"), true);
        if (!IsCli)
        {
            Row(CleanupCategory.OptInGlobalScratch, Get("GlobalScratch"), Get("GlobalHint"), true);
            Row(CleanupCategory.LegacyGeminiAppData, Get("Legacy"), Get("LegacyHint"), true);
        }

        _allRows = [.. _defaultRows, .. _optInRows];
        if (!IsCli && _rowByCategory.TryGetValue(CleanupCategory.OrphansAndLocks, out var orphansRow))
            _rowByDisplayGroup[(int)CleanupCategory.UpdaterInstallers] = orphansRow;
    }

    private void AddManifestRow(CategoryRowView model, bool isOptIn)
    {
        var vm = new ManifestRowVm(model);
        _rowByCategory[vm.Category] = vm;
        if ((uint)vm.Category < (uint)_rowByDisplayGroup.Length)
            _rowByDisplayGroup[(int)vm.Category] = vm;
        if (isOptIn) _optInRows.Add(vm);
        else _defaultRows.Add(vm);
    }

    private int ComputeSelectionMask()
    {
        int mask = 0;
        foreach (var row in _allRows)
        {
            if (row.IsSelected)
                mask |= 1 << (int)row.Category;
        }
        return mask;
    }

    private HashSet<CleanupCategory> BuildSelectedCategorySet()
    {
        var set = new HashSet<CleanupCategory>(_allRows.Length);
        foreach (var row in _allRows)
        {
            if (row.IsSelected)
                set.Add(row.Category);
        }
        return set;
    }

    private CleanupOptions BuildCurrentOptions(bool forceIncludeAllForScan = false, bool useRecycleBin = true)
    {
        bool IsOn(CleanupCategory cat) => _rowByCategory.TryGetValue(cat, out var row) && (forceIncludeAllForScan || row.IsSelected);

        var options = new CleanupOptions
        {
            IncludeDeletedTrees = IsOn(CleanupCategory.DeletedTrees),
            IncludeSubagents = IsOn(CleanupCategory.IdleSubagents),
            IncludeOrphans = IsOn(CleanupCategory.OrphansAndLocks),
            IncludeUpdater = !IsCli && IsOn(CleanupCategory.OrphansAndLocks),
            IncludeLegacy = IsOn(CleanupCategory.LegacyGeminiAppData),
            IncludeCaches = IsOn(CleanupCategory.SafeBrowserCaches),
            IncludeVacuum = true,
            CleanActiveScratch = IsOn(CleanupCategory.OptInActiveScratch),
            CleanGlobalScratch = IsOn(CleanupCategory.OptInGlobalScratch),
            IdleDays = _idleDays,
            UseRecycleBin = useRecycleBin
        };
        options.ConfirmedDeletedRoots.UnionWith(_confirmedRoots);
        return options;
    }

    // ==================== LIVE PROCESS POLLING & AUTO-UNLOCK ====================

    private void StartObservation()
    {
        ref IndexObserver? slot = ref (IsCli ? ref _cliObserver : ref _desktopObserver);
        if (slot is { Failed: false })
        {
            _observer = slot;
            return;
        }
        slot?.Dispose();
        slot = null;
        try { slot = new IndexObserver(_engine.AgyDir, System.IO.Path.GetFileName(_engine.HubPath)); }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        { /* Manual scans and normal scheduled observation remain available. */ }
        _observer = slot;
    }

    private void ShowObservationStatus(ScanResult scan)
    {
        bool watching = _observer is { Failed: false };
        bool limited = scan.ObservationLimited;
        ObserveLabel.Text = limited ? Get("Limited") : watching ? Get("Watching") : Get("ManualScan");
        ObserveLabel.ToolTip = limited
            ? IsCurrentlyRunning ? Format("RelationsBusy", ClientName)
                : Get("RelationsUnknown")
            : watching ? Get("WatchTip")
            : Get("ManualTip");
        if (scan.PeerReadLimited)
            ObserveLabel.ToolTip += Get("PeerLimited");
    }

    private async Task PollProcessStatusAsync()
    {
        if (Interlocked.Exchange(ref _isPollingProcesses, 1) == 1) return;
        try
        {
            var engine = _engine;
            var procs = await Task.Run(engine.LiveClients);
            if (engine != _engine) return;
            bool nowRunning = procs.Count > 0;
            bool wasRunning = _wasAntigravityRunning ?? nowRunning;

            if (!IsLoaded || _cleanupWindowClosed || _isBusy || ConfirmModalOverlay.IsVisible || MissingOverlay.IsVisible
                || InterruptedOverlay.IsVisible || SchedulerPopoverOverlay.IsVisible) return;
            _liveProcesses = procs;
            _wasAntigravityRunning = nowRunning;

            UpdateProcessLockBadge(procs);

            if (_observer is { Failed: true })
            {
                StartObservation();
                await RunScanAsync(quiet: true);
                return;
            }
            if (wasRunning && !nowRunning)
            {
                ShowToast(Format("Exited", ClientName),
                    Get("Refreshing"));
                if (!_isBusy)
                {
                    await RunScanAsync();
                }
            }
            else if (_observer?.Take() == true)
            {
                await RunScanAsync(quiet: true);
            }
            else if (!wasRunning && nowRunning && _lastScan != null && !_isBusy)
            {
                RecalculateSelectionSummary();
            }
        }
        catch
        {
            // Ignore transient process query failures
        }
        finally
        {
            Interlocked.Exchange(ref _isPollingProcesses, 0);
        }
    }

    private bool IsCurrentlyRunning =>
        _liveProcesses.Count > 0 || (_wasAntigravityRunning == null && (_lastScan?.IsAntigravityRunning ?? false));

    private void UpdateProcessLockBadge(List<string> procs)
    {
        bool running = procs.Count > 0;
        if (running)
        {
            ProcessLockDot.SetResourceReference(Shape.FillProperty, "Accent");
            ProcessLockText.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            ProcessLockText.Text = Format("Running", ClientName, procs.Count);

            var sb = new StringBuilder();
            sb.AppendLine(Format("Processes", procs.Count, ClientName));
            foreach (var p in procs.Take(10))
                sb.AppendLine($"· {Localize(p)}");
            if (procs.Count > 10)
                sb.Append(Format("MoreProcesses", procs.Count - 10));
            ProcessLockPill.ToolTip = sb.ToString().TrimEnd();
        }
        else
        {
            ProcessLockDot.SetResourceReference(Shape.FillProperty, "StatusOk");
            ProcessLockText.SetResourceReference(TextBlock.ForegroundProperty, "Ink2");
            ProcessLockText.Text = Format("Stopped", ClientName);
            ProcessLockPill.ToolTip = Format("StoppedTip", ClientName);
        }
    }

    // ==================== SCAN & DATA PROJECTION ====================

    private async Task RunScanAsync(bool reuseVerification = false, bool quiet = false, Task<bool>? afterTransition = null,
        bool animateVerifiedCapacity = false, Task? particleForegroundGone = null)
    {
        if (_isBusy) return;
        SetBusy(true, quiet ? null : Get("Scanning"));
        if (!quiet && _observer == null && IsLoaded) StartObservation();

        try
        {
            var fullOpts = BuildCurrentOptions(forceIncludeAllForScan: true);
            if (!reuseVerification) _observer?.ResetPending();
            var scan = await Task.Run(() => reuseVerification
                ? _engine.ReevaluateFromSnapshot(fullOpts) ?? _engine.Scan(fullOpts)
                : _engine.Scan(fullOpts));
            if (_confirmedRoots.Count > 0 && _lastScan is { } before
                && !MissingRoot.SameConfirmedGroups(before, scan, _confirmedRoots))
            {
                _confirmedRoots.Clear();
                fullOpts.ConfirmedDeletedRoots.Clear();
                scan = _engine.ReevaluateFromSnapshot(fullOpts) ?? await Task.Run(() => _engine.Scan(fullOpts));
                ShowToast(Get("Cleared"), Get("MembersChanged"));
            }
            bool overlapParticleTail = false;
            if (animateVerifiedCapacity && afterTransition is { IsCompleted: false } && particleForegroundGone != null
                && !scan.Interrupted && CanPlayCleanupPolish && _lastScan is { Interrupted: false } beforeMotion
                // Opening or closing a safety banner can resize the live row
                // viewport. Present the real state normally in that case.
                && beforeMotion.DbLoadFailed == scan.DbLoadFailed
                && beforeMotion.HasUnverifiedIndexedRefs == scan.HasUnverifiedIndexedRefs)
            {
                // Wait for the actual last glyphs to dissolve, or for an
                // earlier cancellation. The scan is already available here.
                await Task.WhenAny(particleForegroundGone, afterTransition);
                overlapParticleTail = particleForegroundGone.IsCompletedSuccessfully
                    && !afterTransition.IsCompleted && CanPlayCleanupPolish;
            }
            var previousPositions = !overlapParticleTail && afterTransition != null
                ? await FinishPendingRowTransitionAsync(afterTransition) : null;
            if (_cleanupWindowClosed) return;
            var polishStart = animateVerifiedCapacity ? CaptureCleanupPolishStart() : null;
            _lastScan = scan;
            _liveProcesses = [.. scan.RunningProcesses];
            _wasAntigravityRunning = scan.IsAntigravityRunning;
            _holdPendingListForParticleTail = overlapParticleTail;
            try
            {
                _quietRefresh = quiet;
                try { ApplyScanToUi(prepareCapacityTransition: polishStart != null); }
                finally { _quietRefresh = false; }
                if (overlapParticleTail)
                {
                    // Only the list remains visually frozen. Use the new,
                    // verified scan's capacity while the last dust fades.
                    StartCleanupPolish(polishStart);
                    previousPositions = await FinishPendingRowTransitionAsync(afterTransition!);
                }
            }
            finally { _holdPendingListForParticleTail = false; }
            if (_cleanupWindowClosed) return;
            if (overlapParticleTail)
            {
                _resetInspector = true;
                try { RefreshInspectorPendingList(); }
                finally { _resetInspector = false; }
            }
            if (!overlapParticleTail) StartCleanupPolish(polishStart);
            PlayPendingCompaction(previousPositions);
        }
        catch (Exception ex)
        {
            if (afterTransition != null)
            {
                PendingAnnihilation.Cancel();
                await afterTransition;
            }
            if (_cleanupWindowClosed) return;
            _lastScan = null;
            _vaultDirty = false;
            _confirmedRoots.Clear();
            _inspectorItems = [];
            _lastUsers = _lastAgents = [];
            _lastPrefixes = [];
            TopItemsList.ItemsSource = null;
            ProtectedUsersList.ItemsSource = null;
            KeptReusedList.ItemsSource = null;
            ManualWhitelistList.ItemsSource = null;
            StopCleanupPolish();
            HeroSizeText.SetResourceReference(TextBlock.TextProperty, "Str.ScanFailed");
            AppendLog(Format("ScanError", ex.Message));
            HeroSummaryText.SetResourceReference(TextBlock.TextProperty, "Str.Incomplete");
            MissingBtn.Visibility = Visibility.Collapsed;
            InspectInterruptedBtn.Visibility = Visibility.Collapsed;
            DbErrorBanner.Visibility = Visibility.Collapsed;
            ShowToast(Get("ScanNotDone"), Get("NotStarted"), showLogsAction: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// Reuse the graph and refresh the whitelist. Fall back to a disk scan for missing categories.
    /// </summary>
    private async Task ReevaluateOrScanAsync()
    {
        var fullOpts = BuildCurrentOptions(forceIncludeAllForScan: true);
        ScanResult? fastScan;
        try { fastScan = _engine.ReevaluateFromSnapshot(fullOpts); }
        catch (Exception) { await RunScanAsync(); return; }
        if (fastScan != null)
        {
            if (_confirmedRoots.Count > 0 && (_lastScan == null || !MissingRoot.SameConfirmedGroups(_lastScan, fastScan, _confirmedRoots)))
            {
                _confirmedRoots.Clear();
                await RunScanAsync();
                return;
            }
            _lastScan = fastScan;
            if (_wasAntigravityRunning == null)
            {
                _liveProcesses = [.. fastScan.RunningProcesses];
                _wasAntigravityRunning = fastScan.IsAntigravityRunning;
            }
            ApplyScanToUi();
            return;
        }

        await RunScanAsync();
    }

    private static CleanupCategory DisplayGroup(CleanupCategory cat)
        => cat == CleanupCategory.UpdaterInstallers ? CleanupCategory.OrphansAndLocks : cat;

    private void ApplyScanToUi(bool prepareCapacityTransition = false)
    {
        if (_lastScan == null) return;
        var scan = _lastScan;

        UpdateProcessLockBadge(_liveProcesses);

        ShowObservationStatus(scan);
        // Inverted Ink DB-failure strip (DESIGN.md §2)
        if (scan.DbLoadFailed || scan.Interrupted || scan.HasUnverifiedIndexedRefs)
        {
            DbErrorBanner.Visibility = Visibility.Visible;
            DbErrorTitleText.Text = scan.Interrupted
                ? Get("Paused")
                : scan.DbLoadFailed ? Get("DbUnavailable")
                : Get("LinksUnknown");
            string guidance = scan.DbLoadFailed || scan.HasUnverifiedIndexedRefs
                ? IsCurrentlyRunning
                    ? Format("QuitAndRescan", ClientName)
                    : Get("Retry")
                : "";
            DbErrorDetailText.Text = scan.Interrupted
                ? (Get("CheckLast") + guidance).TrimEnd() : guidance;
            var diagnostic = string.Join(Environment.NewLine,
                new[] { scan.DbLoadError, scan.UnverifiedIndexedRefsError }.Where(x => !string.IsNullOrWhiteSpace(x)));
            DbErrorDetailText.ToolTip = diagnostic.Length > 0 ? Localize(diagnostic) : DbErrorDetailText.Text;
        }
        else
        {
            DbErrorBanner.Visibility = Visibility.Collapsed;
        }
        InspectInterruptedBtn.Visibility = scan.Interrupted ? Visibility.Visible : Visibility.Collapsed;
        RefreshMissingReviewEntry(scan);
        UpdateManifestHeight();

        // Single-pass O(N) category aggregation
        const int CatSlots = 16;
        Span<long> catBytes = stackalloc long[CatSlots];
        Span<int> catItems = stackalloc int[CatSlots];
        Span<int> catFiles = stackalloc int[CatSlots];
        var catConvs = new HashSet<string>?[CatSlots];

        foreach (var act in scan.Actions)
        {
            if (act.Kind == ActionKind.DbRows) continue;
            int idx = (int)DisplayGroup(act.Category);
            if ((uint)idx >= CatSlots) continue;
            catBytes[idx] += act.SizeBytes;
            catItems[idx]++;
            catFiles[idx] += act.FileCount;
            if (!string.IsNullOrEmpty(act.ConvId))
            {
                var set = catConvs[idx] ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(act.ConvId);
            }
        }

        foreach (var row in _allRows)
        {
            int idx = (int)row.Category;
            long bytes = (uint)idx < CatSlots ? catBytes[idx] : 0;
            int items = (uint)idx < CatSlots ? catItems[idx] : 0;
            int files = (uint)idx < CatSlots ? catFiles[idx] : 0;
            int convs = (uint)idx < CatSlots ? (catConvs[idx]?.Count ?? 0) : 0;
            row.UpdateMetrics(bytes, items, files, convs);
        }

        // Pre-sort actions once per scan/re-eval so search & filter stay O(N) without re-sorting
        var sorted = new List<CleanupAction>(scan.Actions.Count);
        foreach (var action in scan.Actions)
            if (action.Kind != ActionKind.DbRows) sorted.Add(action);
        sorted.Sort(static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        // Reuse unchanged display objects only. Every execution reads the
        // current ScanResult and goes through the full approval pipeline.
        if (sorted.Count != _inspectorItems.Length)
            _inspectorItems = new InspectorActionVm?[sorted.Count];
        else
        {
            for (int i = 0; i < sorted.Count; i++)
            {
                if (_inspectorItems[i] is not { } item) continue;
                var old = item.Action;
                var next = sorted[i];
                if (old.Category != next.Category || old.Kind != next.Kind || old.TargetPath != next.TargetPath
                    || old.SizeBytes != next.SizeBytes || old.FileCount != next.FileCount || old.ConvId != next.ConvId
                    || old.Reason != next.Reason || old.RequiresOffline != next.RequiresOffline
                    || old.DirManifestHash != next.DirManifestHash || old.FileContentSha256 != next.FileContentSha256)
                    _inspectorItems[i] = null;
            }
        }
        _sortedScanActions = sorted;

        // Right-aligned protected summary line ("保留 X · N 会话")
        int vaultTotalCount = scan.ProtectedActiveUsers.Count + scan.KeptReusedSubagents.Count;
        VaultSummaryText.Text = Format("ChatCount", vaultTotalCount);
        VaultSizeText.Text = scan.DbLoadFailed ? Get("CantCheck") : Formatters.FormatSize(scan.ActiveProtectedTotalBytes);

        _vaultDirty = true;
        if (TabProtected.IsChecked == true)
        {
            RebuildProtectedVaultPanel(scan);
            _vaultDirty = false;
        }
        else
        {
            int standaloneCount = CountStandaloneWhitelistPrefixes(scan);
            BadgeVaultCount.Text = (vaultTotalCount + standaloneCount).ToString();
        }
        _lastRenderedSelectionMask = -1;
        _resetInspector = true;
        try { RecalculateSelectionSummary(prepareCapacityTransition); }
        finally { _resetInspector = false; }
    }

    private static string FormatScanTimingLabel(ScanResult scan)
    {
        double ms = scan.Timings.TotalMs > 0 ? scan.Timings.TotalMs : scan.ScanDurationMs;
        if (scan.Timings.FromMemorySnapshot)
            return ms < 0.1 ? "< 0.1 ms" : $"{ms:0.0} ms";

        if (ms < 1.0) return "< 1 ms";
        if (ms < 1000.0) return $"{ms:0} ms";
        return $"{ms:0} ms";
    }

    private static string FormatPhaseMs(double ms)
        => ms <= 0.0 ? "0.0 ms" : ms < 0.1 ? "< 0.1 ms" : $"{ms:0.0} ms";

    private ToolTip BuildHeroTimingTooltip(ScanResult scan)
    {
        var t = scan.Timings;
        double total = t.TotalMs > 0 ? t.TotalMs : scan.ScanDurationMs;
        var monoFont = (FontFamily)FindResource("MonoFont");
        var panel = new StackPanel();

        var title = new TextBlock
        {
            Text = t.FromMemorySnapshot ? Get("Recalculated") : Get("Duration"),
            FontSize = 11.5,
            FontWeight = FontWeights.Medium
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Bg");
        panel.Children.Add(title);

        var breakdown = new TextBlock
        {
            Text = Format("Timing", FormatPhaseMs(total), FormatPhaseMs(t.ProcessMs), FormatPhaseMs(t.DbMs), FormatPhaseMs(t.FsMs), FormatPhaseMs(t.RelationMs)),
            FontFamily = monoFont,
            FontSize = 11,
            Opacity = 0.80,
            Margin = new Thickness(0, 4, 0, 0)
        };
        Typography.SetNumeralAlignment(breakdown, FontNumeralAlignment.Tabular);
        breakdown.SetResourceReference(TextBlock.ForegroundProperty, "Bg");
        panel.Children.Add(breakdown);

        var hint = new TextBlock
        {
            Text = t.FromMemorySnapshot
                ? Get("FullScan")
                : Get("Snapshot"),
            FontSize = 11,
            Opacity = 0.65,
            Margin = new Thickness(0, 4, 0, 0)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Bg");
        panel.Children.Add(hint);

        return new ToolTip { Content = panel };
    }

    private void RecalculateSelectionSummary(bool prepareCapacityTransition = false)
    {
        if (_lastScan == null) return;
        StopCleanupPolish();
        var scan = _lastScan;

        _lastRenderedSelectionMask = ComputeSelectionMask();
        var selectedCats = BuildSelectedCategorySet();

        long selectedBytes = 0;
        int selectedFiles = 0;
        int selectedActionCount = 0;
        foreach (var row in _allRows)
        {
            if (row.IsSelected)
            {
                selectedBytes += row.Model.SizeBytes;
                if (row.Category != CleanupCategory.SqliteVacuum) selectedFiles += row.Model.FileCount;
                selectedActionCount += row.Model.ItemCount;
            }
        }

        int optInCheckedCount = 0;
        long optInTotalBytes = 0;
        foreach (var row in _optInRows)
        {
            optInTotalBytes += row.Model.SizeBytes;
            if (row.IsSelected && row.HasBytes) optInCheckedCount++;
        }

        int activeCategories = _allRows.Count(row => row.IsSelected && row.HasBytes);
        int availableCategories = _allRows.Count(row => row.HasBytes);
        ManifestSelectedCountText.Text = $"{activeCategories} / {availableCategories}";
        string optInSizeStr = optInTotalBytes > 0 ? Formatters.FormatSize(optInTotalBytes) : "0 B";
        OptInHeaderSummaryText.Text = Format("Optional", optInSizeStr);
        if (optInCheckedCount > 0)
        {
            OptInCheckedText.Text = Format("Checked", optInCheckedCount);
            OptInCheckedText.Visibility = Visibility.Visible;
        }
        else
        {
            OptInCheckedText.Visibility = Visibility.Collapsed;
        }

        // Commit the authoritative byte count, but don't flash the endpoint
        // before the verified cleanup interpolation takes over the label.
        bool keepStartVisible = prepareCapacityTransition && selectedBytes < _heroCurrentDisplayedBytes;
        _heroCurrentDisplayedBytes = selectedBytes;
        if (!keepStartVisible) HeroSizeText.Text = Formatters.FormatSize(selectedBytes);

        if (selectedBytes > 0 || selectedActionCount > 0)
        {
            string runningSuffix = "";
            if (IsCurrentlyRunning)
            {
                long unlockedBytes = 0;
                foreach (var a in scan.Actions)
                {
                    if (!a.RequiresOffline && a.Kind != ActionKind.DbRows && selectedCats.Contains(DisplayGroup(a.Category)))
                        unlockedBytes += a.SizeBytes;
                }
                runningSuffix = Format("Available", Formatters.FormatSize(unlockedBytes));
            }
            HeroSummaryText.Text = Format("Selection", activeCategories, selectedFiles, runningSuffix);
        }
        else
        {
            HeroSummaryText.Text = _lastScan.DbLoadFailed ? Get("PartialScan")
                : _sortedScanActions.Count > 0 ? Format("Unchecked", _sortedScanActions.Count)
                : Get("Clean");
        }

        if (!ReferenceEquals(_lastTooltipScan, scan))
        {
            HeroSummaryText.ToolTip = BuildHeroTimingTooltip(scan);
            _lastTooltipScan = scan;
        }

        RebuildAnatomyBar(selectedCats, scan.ActiveProtectedTotalBytes);
        RefreshInspectorPendingList(selectedCats, selectedActionCount);
        UpdateCleanButtonState(selectedBytes, selectedActionCount);
    }

    private void UpdateCleanButtonState()
    {
        if (_lastScan == null)
        {
            CleanBtn.IsEnabled = false;
            return;
        }

        long selectedBytes = 0;
        int selectedActionCount = 0;
        foreach (var row in _allRows)
        {
            if (row.IsSelected)
            {
                selectedBytes += row.Model.SizeBytes;
                selectedActionCount += row.Model.ItemCount;
            }
        }
        UpdateCleanButtonState(selectedBytes, selectedActionCount);
    }

    private void UpdateCleanButtonState(long selectedBytes, int selectedActionCount)
    {
        if (_lastScan == null || _isBusy)
        {
            CleanBtn.IsEnabled = false;
            return;
        }

        if (_lastScan.Interrupted)
        {
            CleanBtn.Content = Get("ReviewLast");
            CleanBtn.IsEnabled = false;
            CleanBtn.Style = (Style)FindResource("CleanEmptyButton");
            return;
        }
        if (selectedBytes <= 0 && selectedActionCount == 0)
        {
            CleanBtn.Content = _lastScan.Actions.Count > 0 ? Get("Choose")
                : _lastScan.DbLoadFailed ? Get("LimitedItems") : Get("Nothing");
            CleanBtn.IsEnabled = false;
            CleanBtn.Style = (Style)FindResource("CleanEmptyButton");
        }
        else
        {
            CleanBtn.Content = Format("ReviewCount", selectedActionCount);
            CleanBtn.IsEnabled = true;
            CleanBtn.Style = (Style)FindResource("PrimaryButton");
        }
    }

    // ==================== 48px FULL-BLEED THREE-STATE SPACE BAND (DESIGN.md §1 & §5) ====================

    private string GetBandShortName(CleanupCategory cat) => cat switch
    {
        CleanupCategory.DeletedTrees => Get("Orphans"),
        CleanupCategory.IdleSubagents => Get("Agents"),
        CleanupCategory.SafeBrowserCaches => Get("Browser"),
        CleanupCategory.UpdaterInstallers => Get("Updates"),
        CleanupCategory.LegacyGeminiAppData => Get("OldData"),
        CleanupCategory.OrphansAndLocks => IsCli ? Get("OldLogs") : Get("Runtime"),
        CleanupCategory.SqliteVacuum => Get("Compact"),
        CleanupCategory.OptInActiveScratch => Get("ChatTemp"),
        CleanupCategory.OptInGlobalScratch => Get("OtherTemp"),
        _ => cat.ToString()
    };

    private double MeasureMicroTextWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0.0;
        var uiFont = (FontFamily)FindResource("UiFont");
        var typeface = new Typeface(uiFont, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            11.0,
            Brushes.Black,
            ppd);
        return ft.WidthIncludingTrailingWhitespace;
    }

    private List<AnatomySegment> BuildStateBandSegments(
        List<ManifestRowVm> rows,
        bool isSelected,
        long totalAllBytes,
        double availWidth,
        double minBlockPx)
    {
        var result = new List<AnatomySegment>();
        if (rows.Count == 0 || totalAllBytes <= 0) return result;

        var kept = new List<ManifestRowVm>();
        var small = new List<ManifestRowVm>();
        foreach (var r in rows)
        {
            double estPx = (double)r.Model.SizeBytes / totalAllBytes * availWidth;
            if (estPx >= minBlockPx) kept.Add(r);
            else small.Add(r);
        }

        foreach (var r in kept)
        {
            result.Add(new AnatomySegment
            {
                Category = r.Category,
                Row = r,
                MergedRows = [r],
                ShortName = GetBandShortName(r.Category),
                FullName = r.FullName,
                Bytes = r.Model.SizeBytes,
                CountSummary = r.CountSummary,
                IsSelected = isSelected,
                IsVault = false,
                IsMerged = false
            });
        }

        if (small.Count >= 2)
        {
            long sumBytes = 0;
            int sumItems = 0;
            foreach (var r in small)
            {
                sumBytes += r.Model.SizeBytes;
                sumItems += r.Model.ItemCount;
            }
            result.Add(new AnatomySegment
            {
                Category = null,
                Row = null,
                MergedRows = small,
                ShortName = Format("Other", small.Count),
                FullName = Format("Other", small.Count),
                Bytes = sumBytes,
                CountSummary = Format("Items", sumItems),
                IsSelected = isSelected,
                IsVault = false,
                IsMerged = true
            });
        }
        else if (small.Count == 1)
        {
            var r = small[0];
            result.Add(new AnatomySegment
            {
                Category = r.Category,
                Row = r,
                MergedRows = [r],
                ShortName = GetBandShortName(r.Category),
                FullName = r.FullName,
                Bytes = r.Model.SizeBytes,
                CountSummary = r.CountSummary,
                IsSelected = isSelected,
                IsVault = false,
                IsMerged = false
            });
        }

        return result;
    }

    private void RebuildAnatomyBar(HashSet<CleanupCategory> selectedCats, long protectedBytes)
    {
        AnatomyBarGrid.ColumnDefinitions.Clear();
        AnatomyBarGrid.Children.Clear();
        _anatomyBlockMap.Clear();
        _anatomyVisuals.Clear();
        _vaultBlockVisual = null;

        bool isDark = ThemeManager.IsDark;
        const double MinBlockPx = 28.0;
        const double GapPx = 2.0;

        // Fixed 3-section order per DESIGN.md §5:
        // 1. Orange (selected, size desc) -> 2. Outline (unselected, size desc) -> 3. Ink hatch (protected)
        var selectedRows = _allRows
            .Where(r => selectedCats.Contains(r.Category) && r.Model.SizeBytes > 0)
            .OrderByDescending(r => r.Model.SizeBytes)
            .ToList();

        var unselectedRows = _allRows
            .Where(r => !selectedCats.Contains(r.Category) && r.Model.SizeBytes > 0)
            .OrderByDescending(r => r.Model.SizeBytes)
            .ToList();

        long totalBytes = selectedRows.Sum(r => r.Model.SizeBytes)
                          + unselectedRows.Sum(r => r.Model.SizeBytes)
                          + Math.Max(0, protectedBytes);

        if (totalBytes <= 0)
        {
            AnatomyEmptyState.Visibility = Visibility.Visible;
            _lastAnatomyRenderedWidth = AnatomyBarGrid.ActualWidth;
            return;
        }

        AnatomyEmptyState.Visibility = Visibility.Collapsed;

        double availWidth = AnatomyBarGrid.ActualWidth > 60
            ? AnatomyBarGrid.ActualWidth
            : (ActualWidth > 60 ? ActualWidth : 1100.0);
        _lastAnatomyRenderedWidth = availWidth;

        var segments = new List<AnatomySegment>();
        segments.AddRange(BuildStateBandSegments(selectedRows, isSelected: true, totalBytes, availWidth, MinBlockPx));
        segments.AddRange(BuildStateBandSegments(unselectedRows, isSelected: false, totalBytes, availWidth, MinBlockPx));

        if (protectedBytes > 0)
        {
            segments.Add(new AnatomySegment
            {
                Category = null,
                Row = null,
                MergedRows = [],
                ShortName = Get("Keep"),
                FullName = Get("ProtectedChats"),
                Bytes = protectedBytes,
                CountSummary = Format("Conversations", (_lastScan?.ProtectedActiveUsers.Count ?? 0) + (_lastScan?.KeptReusedSubagents.Count ?? 0)),
                IsSelected = false,
                IsVault = true,
                IsMerged = false
            });
        }

        // Exact water-filling pixel allocation: every block >= 28px floor, 2px Bg gaps between blocks
        double totalGaps = Math.Max(0, segments.Count - 1) * GapPx;
        double usableW = Math.Max(1.0, availWidth - totalGaps);
        double floor = Math.Min(MinBlockPx, usableW / segments.Count);
        double[] widths = new double[segments.Count];
        bool[] pinned = new bool[segments.Count];

        while (true)
        {
            double pinnedW = 0.0;
            long freeBytes = 0;
            for (int i = 0; i < segments.Count; i++)
            {
                if (pinned[i]) pinnedW += widths[i];
                else freeBytes += segments[i].Bytes;
            }
            double remW = Math.Max(0.0, usableW - pinnedW);
            bool anyNewPin = false;
            for (int i = 0; i < segments.Count; i++)
            {
                if (pinned[i]) continue;
                double w = freeBytes > 0 ? remW * segments[i].Bytes / freeBytes : remW / segments.Count;
                if (w < floor)
                {
                    widths[i] = floor;
                    pinned[i] = true;
                    anyNewPin = true;
                }
                else
                {
                    widths[i] = w;
                }
            }
            if (!anyNewPin) break;
        }

        var accentBrush = (LinearGradientBrush)FindResource("AccentBtnBg");
        var secondary = accentBrush.Clone();
        foreach (var stop in secondary.GradientStops)
        {
            var c = stop.Color;
            stop.Color = Color.FromRgb((byte)(c.R * 0.94), (byte)(c.G * 0.94), (byte)(c.B * 0.94));
        }
        secondary.Freeze();
        bool firstSelected = true;
        var inkOutlineBrush = ThemeManager.CreateInkOutlineBrush(isDark);
        var vaultHatchBrush = ThemeManager.CreateVaultHatchBrush(isDark);

        double slotX = 0;
        for (int colIndex = 0; colIndex < segments.Count; colIndex++)
        {
            var seg = segments[colIndex];
            bool isLast = colIndex == segments.Count - 1;
            double blockPxWidth = widths[colIndex];
            double colSlotWidth = blockPxWidth + (isLast ? 0.0 : GapPx);
            double rawPct = (double)seg.Bytes / totalBytes;

            AnatomyBarGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(Math.Max(1.0, colSlotWidth), GridUnitType.Star)
            });

            bool isFocused = !seg.IsVault && seg.MergedRows.Any(r => _focusedCategories.Contains(r.Category));
            bool isDimmed = _focusedCategories.Count > 0 && !isFocused && !seg.IsVault;

            var block = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(0),
                Margin = new Thickness(0, 0, isLast ? 0 : GapPx, 0),
                Cursor = Cursors.Hand,
                SnapsToDevicePixels = true,
                ClipToBounds = true,
                Tag = seg
            };
            string autoId = seg.IsVault
                ? "AnatomyBlock_Vault"
                : seg.IsMerged
                    ? (seg.IsSelected ? "AnatomyBlock_Other_Selected" : "AnatomyBlock_Other_Unselected")
                    : $"AnatomyBlock_{seg.Category}";
            AutomationProperties.SetAutomationId(block, autoId);
            AutomationProperties.SetName(block, $"{seg.ShortName} {Formatters.FormatSize(seg.Bytes)}");

            var bgLayer = new Border
            {
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };

            var focusOverlay = new Border
            {
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };

            var contentHost = new Grid { ClipToBounds = true };
            contentHost.Children.Add(bgLayer);

            if (seg.IsVault)
            {
                bgLayer.Background = vaultHatchBrush;
                bgLayer.BorderBrush = (Brush)FindResource("RailBorder");
                bgLayer.BorderThickness = new Thickness(1);
                var vaultContent = BuildVaultBlockContent(seg, blockPxWidth);
                if (vaultContent != null) contentHost.Children.Add(vaultContent);
            }
            else if (seg.IsSelected)
            {
                bgLayer.Background = firstSelected ? accentBrush : secondary;
                firstSelected = false;
                bgLayer.BorderBrush = (Brush)FindResource("TopSpecular");
                bgLayer.BorderThickness = new Thickness(0, 1, 0, 0);
                var catContent = BuildCategoryBlockContent(seg, blockPxWidth, isSelected: true);
                if (catContent != null) contentHost.Children.Add(catContent);
            }
            else
            {
                bgLayer.Background = Brushes.Transparent;
                bgLayer.BorderBrush = inkOutlineBrush;
                bgLayer.BorderThickness = new Thickness(1);
                var catContent = BuildCategoryBlockContent(seg, blockPxWidth, isSelected: false);
                if (catContent != null) contentHost.Children.Add(catContent);
            }

            contentHost.Children.Add(focusOverlay);
            block.Child = contentHost;
            block.ToolTip = BuildSegmentTooltip(seg, rawPct);

            var visual = new AnatomyBlockVisual(block, bgLayer, focusOverlay, seg, slotX, blockPxWidth);
            slotX += colSlotWidth;
            ApplyBlockFocusVisual(visual, isFocused, isDimmed, isHovered: false);

            if (seg.IsVault)
            {
                _vaultBlockVisual = visual;
            }
            else
            {
                _anatomyVisuals.Add(visual);
                foreach (var mr in seg.MergedRows)
                    _anatomyBlockMap[mr.Category] = visual;
            }

            block.MouseEnter += (_, _) =>
            {
                if (_isReclaimAnimating) return;
                if (!seg.IsVault)
                {
                    foreach (var mr in seg.MergedRows) mr.IsBarHovered = true;
                    bool focusedNow = seg.MergedRows.Any(r => _focusedCategories.Contains(r.Category));
                    ApplyBlockFocusVisual(visual, isFocused: focusedNow, isDimmed: false, isHovered: true);
                }
                else
                {
                    ApplyBlockFocusVisual(visual, isFocused: false, isDimmed: false, isHovered: true);
                }
            };

            block.MouseLeave += (_, _) =>
            {
                if (_isReclaimAnimating) return;
                if (!seg.IsVault)
                {
                    foreach (var mr in seg.MergedRows) mr.IsBarHovered = false;
                    bool stillFocused = seg.MergedRows.Any(r => _focusedCategories.Contains(r.Category));
                    bool stillDimmed = _focusedCategories.Count > 0 && !stillFocused;
                    ApplyBlockFocusVisual(visual, stillFocused, stillDimmed, isHovered: false);
                }
                else
                {
                    ApplyBlockFocusVisual(visual, isFocused: false, isDimmed: false, isHovered: false);
                }
            };

            block.MouseLeftButtonUp += (_, _) =>
            {
                if (_isReclaimAnimating) return;
                if (seg.IsVault)
                {
                    TabProtected.IsChecked = true;
                }
                else if (seg.Category.HasValue)
                {
                    ToggleCategoryFocus(seg.Category.Value);
                }
                else if (seg.MergedRows.Count > 0)
                {
                    ToggleCategoryFocus(seg.MergedRows.Select(r => r.Category).ToArray());
                }
            };

            Grid.SetColumn(block, colIndex);
            AnatomyBarGrid.Children.Add(block);
        }
    }

    private void ApplyBlockFocusVisual(AnatomyBlockVisual visual, bool isFocused, bool isDimmed, bool isHovered)
    {
        if (visual.Segment.IsVault)
        {
            visual.FocusOverlay.BorderBrush = isHovered ? (Brush)FindResource("Ink") : Brushes.Transparent;
            visual.FocusOverlay.BorderThickness = isHovered ? new Thickness(1.5) : new Thickness(0);
            return;
        }

        if (isFocused)
        {
            visual.Block.Opacity = 1.0;
            visual.BgLayer.Opacity = 1.0;
            visual.FocusOverlay.BorderBrush = (Brush)FindResource("Ink");
            visual.FocusOverlay.BorderThickness = new Thickness(2);
        }
        else if (isHovered)
        {
            visual.Block.Opacity = 1.0;
            visual.BgLayer.Opacity = 1.0;
            visual.FocusOverlay.BorderBrush = (Brush)FindResource("Ink");
            visual.FocusOverlay.BorderThickness = new Thickness(1.5);
        }
        else if (isDimmed)
        {
            if (visual.Segment.IsSelected)
            {
                // Dim Accent background while keeping OnAccent text at 1.0 opacity (>= 4.6:1 contrast in Light & Dark)
                visual.Block.Opacity = 1.0;
                visual.BgLayer.Opacity = ThemeManager.IsDark ? 0.78 : 0.65;
            }
            else
            {
                // Keep unselected outline label >= 3.3:1 contrast in Light & Dark
                visual.BgLayer.Opacity = 1.0;
                visual.Block.Opacity = 0.72;
            }
            visual.FocusOverlay.BorderBrush = Brushes.Transparent;
            visual.FocusOverlay.BorderThickness = new Thickness(0);
        }
        else
        {
            visual.Block.Opacity = 1.0;
            visual.BgLayer.Opacity = 1.0;
            visual.FocusOverlay.BorderBrush = Brushes.Transparent;
            visual.FocusOverlay.BorderThickness = new Thickness(0);
        }
    }

    private void UpdateAnatomyFocusVisuals()
    {
        if (_anatomyVisuals.Count == 0) return;

        foreach (var visual in _anatomyVisuals)
        {
            bool isFocused = visual.Segment.MergedRows.Any(r => _focusedCategories.Contains(r.Category));
            bool isDimmed = _focusedCategories.Count > 0 && !isFocused;
            ApplyBlockFocusVisual(visual, isFocused, isDimmed, isHovered: false);
        }
    }

    /// <summary>
    /// Bottom-left aligned (12 left, 8 bottom) band label with exact FormattedText measurement so ellipses NEVER appear.
    /// Ladder: Name + Size -> Size only -> short label.
    /// </summary>
    private UIElement? BuildCategoryBlockContent(AnatomySegment seg, double blockPxWidth, bool isSelected)
    {
        if (blockPxWidth < 44) return null;
        var fg = (Brush)FindResource(isSelected ? "OnAccent" : "Ink2");
        double borderDeduct = isSelected ? 0.0 : 2.0;
        double maxTextW = blockPxWidth - 20.0 - borderDeduct; // 12 left + 8 right
        if (maxTextW <= 0) return null;

        string nameText = seg.ShortName;
        string fullSizeText = Formatters.FormatSize(seg.Bytes);
        string compactSizeText = CompactSizeLabel(seg.Bytes);

        double nameW = MeasureMicroTextWidth(nameText) + 4.0;
        double fullSizeW = MeasureMicroTextWidth(fullSizeText) + 4.0;
        double compactSizeW = MeasureMicroTextWidth(compactSizeText) + 4.0;

        // Tier 1: Name + Size, bottom-left (left 12, bottom 8), zero ellipsis
        if (maxTextW >= nameW && maxTextW >= compactSizeW)
        {
            string chosenSize = maxTextW >= fullSizeW ? fullSizeText : compactSizeText;
            var stack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12, 0, 8, 8)
            };
            stack.Children.Add(new TextBlock
            {
                Text = nameText,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = fg,
                TextTrimming = TextTrimming.None
            });
            var sizeTb = new TextBlock
            {
                Text = chosenSize,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = fg,
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.None
            };
            Typography.SetNumeralAlignment(sizeTb, FontNumeralAlignment.Tabular);
            stack.Children.Add(sizeTb);
            return stack;
        }

        // Tier 2: Size only, bottom-left (left 12, bottom 8), zero ellipsis
        if (maxTextW >= compactSizeW)
        {
            string chosenSize = maxTextW >= fullSizeW ? fullSizeText : compactSizeText;
            var sizeTb = new TextBlock
            {
                Text = chosenSize,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = fg,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12, 0, 8, 8),
                TextTrimming = TextTrimming.None
            };
            Typography.SetNumeralAlignment(sizeTb, FontNumeralAlignment.Tabular);
            return sizeTb;
        }

        // Small blocks retain a short, unique label. The full name and size remain in the tooltip.
        string label = seg.Category switch
        {
            CleanupCategory.DeletedTrees => Get("Remnants"),
            CleanupCategory.IdleSubagents => Get("Sub"),
            CleanupCategory.SafeBrowserCaches => Get("Cache"),
            CleanupCategory.OrphansAndLocks => IsCli ? Get("Logs") : Get("ResidualLabel"),
            CleanupCategory.UpdaterInstallers => Get("Update"),
            CleanupCategory.LegacyGeminiAppData => Get("Old"),
            CleanupCategory.SqliteVacuum => Get("Index"),
            CleanupCategory.OptInActiveScratch => Get("Chat"),
            CleanupCategory.OptInGlobalScratch => Get("Global"),
            _ => $"+{seg.MergedRows.Count}"
        };
        if (MeasureMicroTextWidth(label) + 4 > blockPxWidth - borderDeduct) return null;
        return new TextBlock
        {
            Text = label, FontSize = 11, Foreground = fg,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 8)
        };
    }

    private UIElement? BuildVaultBlockContent(AnatomySegment seg, double blockPxWidth)
    {
        var bg = (Brush)FindResource("Ink");
        var lockGeom = (Geometry)FindResource("Icon.Lock");

        System.Windows.Shapes.Path MakeLock() => new()
        {
            Data = lockGeom,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Stroke = bg,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center
        };

        double maxTextW = blockPxWidth - 20.0; // 12 left + 8 right
        string fullSizeText = Formatters.FormatSize(seg.Bytes);
        string compactSizeText = CompactSizeLabel(seg.Bytes);

        double labelRowW = 14.0 + 4.0 + MeasureMicroTextWidth(Get("Keep")) + 4.0;
        double fullSizeW = MeasureMicroTextWidth(fullSizeText) + 4.0;
        double compactSizeW = MeasureMicroTextWidth(compactSizeText) + 4.0;

        // Tier 1: Lock + "保留" + Size, bottom-left (left 12, bottom 8), zero ellipsis
        if (maxTextW >= labelRowW && maxTextW >= compactSizeW)
        {
            string chosenSize = maxTextW >= fullSizeW ? fullSizeText : compactSizeText;
            var stack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12, 0, 8, 8)
            };
            var top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var lockIcon = MakeLock();
            lockIcon.Margin = new Thickness(0, 0, 4, 0);
            top.Children.Add(lockIcon);
            top.Children.Add(new TextBlock
            {
                Text = Get("Keep"),
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = bg,
                TextTrimming = TextTrimming.None
            });
            stack.Children.Add(top);

            var sizeTb = new TextBlock
            {
                Text = chosenSize,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = bg,
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.None
            };
            Typography.SetNumeralAlignment(sizeTb, FontNumeralAlignment.Tabular);
            stack.Children.Add(sizeTb);
            return stack;
        }

        // Tier 2: Size only, bottom-left (left 12, bottom 8)
        if (maxTextW >= compactSizeW)
        {
            string chosenSize = maxTextW >= fullSizeW ? fullSizeText : compactSizeText;
            var sizeTb = new TextBlock
            {
                Text = chosenSize,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = bg,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12, 0, 8, 8),
                TextTrimming = TextTrimming.None
            };
            Typography.SetNumeralAlignment(sizeTb, FontNumeralAlignment.Tabular);
            return sizeTb;
        }

        // Tier 3: Centered 14px lock icon if >= 28px, else tooltip only
        if (blockPxWidth >= 28.0)
        {
            var lockIcon = MakeLock();
            lockIcon.HorizontalAlignment = HorizontalAlignment.Center;
            return lockIcon;
        }

        return null;
    }

    private ToolTip BuildSegmentTooltip(AnatomySegment seg, double rawPct)
    {
        var panel = new StackPanel();
        var t1 = new TextBlock
        {
            Text = seg.FullName,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium
        };
        t1.SetResourceReference(TextBlock.ForegroundProperty, "Bg");
        panel.Children.Add(t1);

        var t2 = new TextBlock
        {
            Text = Format("Segment", Formatters.FormatSize(seg.Bytes), rawPct * 100, seg.CountSummary),
            FontSize = 11.5,
            Opacity = 0.80,
            Margin = new Thickness(0, 3, 0, 0)
        };
        Typography.SetNumeralAlignment(t2, FontNumeralAlignment.Tabular);
        t2.SetResourceReference(TextBlock.ForegroundProperty, "Bg");
        panel.Children.Add(t2);

        if (seg.IsMerged && seg.MergedRows.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var r in seg.MergedRows)
                sb.AppendLine($"{r.DisplayShortName} · {r.FormattedSize}");
            var detail = new TextBlock
            {
                Text = sb.ToString().TrimEnd(),
                FontSize = 11,
                Opacity = 0.85,
                Margin = new Thickness(0, 4, 0, 0)
            };
            Typography.SetNumeralAlignment(detail, FontNumeralAlignment.Tabular);
            detail.SetResourceReference(TextBlock.ForegroundProperty, "Bg");
            panel.Children.Add(detail);
        }

        string stateHint = seg.IsVault
            ? Get("ProtectedTip")
            : seg.IsSelected
                ? Get("SelectedTip")
                : Get("UncheckedTip");
        var t3 = new TextBlock
        {
            Text = stateHint,
            FontSize = 11,
            Opacity = 0.65,
            Margin = new Thickness(0, 4, 0, 0)
        };
        t3.SetResourceReference(TextBlock.ForegroundProperty, "Bg");
        panel.Children.Add(t3);
        return new ToolTip { Content = panel };
    }

    private static string CompactSizeLabel(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        return $"{mb / 1024.0:0.00} GB";
    }

    private void AnatomyBarGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.WidthChanged ? e.NewSize.Width - e.PreviousSize.Width : 0) > .75)
            StopCleanupPolish();
        if (_lastScan == null || _isReclaimAnimating) return;
        if (Math.Abs(e.NewSize.Width - _lastAnatomyRenderedWidth) < 12) return;
        _anatomyResizeTimer.Stop();
        _anatomyResizeTimer.Start();
    }

    // ==================== CATEGORY FOCUS & RIGHT INSPECTOR ====================

    private void ToggleCategoryFocus(params CleanupCategory[] categories)
    {
        bool reset = _focusedCategories.SetEquals(categories);
        _focusedCategories.Clear();
        if (!reset) _focusedCategories.UnionWith(categories);
        foreach (var row in _allRows)
            row.IsFocused = _focusedCategories.Contains(row.Category);

        if (_focusedCategories.Count > 0)
            TabTopFiles.IsChecked = true;

        if (_lastScan != null)
            UpdateAnatomyFocusVisuals();

        RefreshInspectorPendingList();
    }

    private void RefreshInspectorPendingList(HashSet<CleanupCategory>? selectedCatsOverride = null, int? totalSelectedCountOverride = null)
    {
        if (_lastScan == null || _holdPendingListForParticleTail) return;

        var selectedCats = selectedCatsOverride ?? BuildSelectedCategorySet();
        bool isRunning = IsCurrentlyRunning;

        bool filtered = _focusedCategories.Count > 0;
        if (filtered)
        {
            var row = _rowByCategory[_focusedCategories.First()];
            FilterActiveChip.Visibility = Visibility.Visible;
            string uncheckedTag = row.IsSelected ? "" : Get("UncheckedTag");
            FilterActiveChipText.Text = _focusedCategories.Count == 1
                ? $"{row.DisplayShortName}{uncheckedTag}" : Format("Merged", _focusedCategories.Count);
        }
        else
        {
            FilterActiveChip.Visibility = Visibility.Collapsed;
        }

        string keyword = SearchTextBox.Text.Trim();
        SearchClearBtn.Visibility = string.IsNullOrEmpty(keyword) ? Visibility.Collapsed : Visibility.Visible;
        bool hasKeyword = !string.IsNullOrEmpty(keyword);

        // Keep the matching prefix in the old view until the first changed item.
        // An unchanged refresh needs no second large reference array.
        var previous = TopItemsList.ItemsSource as List<InspectorActionVm>;
        List<InspectorActionVm>? displayed = null;
        int prefix = 0;
        long matchedBytes = 0;
        int offlineLockedCount = 0;

        for (int i = 0; i < _sortedScanActions.Count; i++)
        {
            var a = _sortedScanActions[i];
            int catIdx = (int)a.Category;
            var row = (uint)catIdx < (uint)_rowByDisplayGroup.Length
                ? (_rowByDisplayGroup[catIdx] ?? _rowByCategory[DisplayGroup(a.Category)])
                : _rowByCategory[DisplayGroup(a.Category)];
            CleanupCategory displayGroup = row.Category;

            if (filtered)
            {
                if (!_focusedCategories.Contains(displayGroup)) continue;
            }
            else if (!selectedCats.Contains(displayGroup))
            {
                continue;
            }

            if (hasKeyword)
            {
                bool hit = LocalizeActionReason(a.Reason).Contains(keyword, StringComparison.OrdinalIgnoreCase)
                           || (!string.IsNullOrEmpty(a.TargetPath) && a.TargetPath.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                           || (!string.IsNullOrEmpty(a.ConvId) && a.ConvId.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                           || row.DisplayShortName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }

            matchedBytes += a.SizeBytes;
            if (isRunning && a.RequiresOffline)
                offlineLockedCount++;

            bool locked = isRunning && a.RequiresOffline;
            var item = _inspectorItems[i];
            if (item == null || item.ShowOfflineLock != locked || item.CategoryShortName != row.DisplayShortName)
                _inspectorItems[i] = item = new InspectorActionVm
                {
                    Action = a, CategoryShortName = row.DisplayShortName, ShowOfflineLock = locked
                };
            if (displayed == null)
            {
                if (previous != null && prefix < previous.Count && ReferenceEquals(item, previous[prefix]))
                {
                    prefix++;
                    continue;
                }
                displayed = new List<InspectorActionVm>(_sortedScanActions.Count);
                for (int j = 0; j < prefix; j++) displayed.Add(previous![j]);
            }
            displayed.Add(item);
        }

        // Never mutate an already bound list, even when only its tail changed.
        displayed ??= previous == null ? [] : prefix == previous.Count ? previous : previous.GetRange(0, prefix);
        bool keepList = ReferenceEquals(previous, displayed) || (_quietRefresh && previous != null
            && previous.Count == displayed.Count && previous.Zip(displayed).All(pair =>
                pair.First.TargetPath == pair.Second.TargetPath && pair.First.SizeBytes == pair.Second.SizeBytes
                && pair.First.Reason == pair.Second.Reason && pair.First.ShowOfflineLock == pair.Second.ShowOfflineLock
                && pair.First.CategoryShortName == pair.Second.CategoryShortName && pair.First.ConvId == pair.Second.ConvId
                && pair.First.Action.Kind == pair.Second.Action.Kind && pair.First.Action.Category == pair.Second.Action.Category));
        if (!keepList)
        {
            PendingAnnihilation.Cancel();
            TopItemsList.ItemsSource = displayed;
        }
        else if (!_quietRefresh && _resetInspector && displayed.Count > 0)
        {
            TopItemsList.SelectedIndex = -1;
            TopItemsList.ScrollIntoView(displayed[0]);
        }

        if (isRunning && offlineLockedCount > 0)
        {
            OfflineRunningNotice.Text = Format("Offline", ClientName, offlineLockedCount);
            OfflineRunningNotice.Visibility = Visibility.Visible;
        }
        else
        {
            OfflineRunningNotice.Visibility = Visibility.Collapsed;
        }

        int totalSelectedActionCount;
        if (totalSelectedCountOverride.HasValue)
        {
            totalSelectedActionCount = totalSelectedCountOverride.Value;
        }
        else
        {
            totalSelectedActionCount = 0;
            foreach (var row in _allRows)
            {
                if (row.IsSelected)
                    totalSelectedActionCount += row.Model.ItemCount;
            }
        }
        BadgePendingCount.Text = totalSelectedActionCount.ToString();

        PendingShowingNote.Text = Format("MatchCount", displayed.Count, Formatters.FormatSize(matchedBytes));
        FilterStatusStrip.Visibility = filtered || hasKeyword ? Visibility.Visible : Visibility.Collapsed;
        if (!keepList && displayed.Count != 0) TopItemsList.ScrollIntoView(displayed[0]);

        if (displayed.Count == 0)
        {
            TopItemsList.Visibility = Visibility.Collapsed;
            PendingEmptyState.Visibility = Visibility.Visible;
            if (hasKeyword || filtered)
            {
                PendingEmptyTitle.Text = Get("NoMatches");
                PendingEmptySubtitle.Text = hasKeyword
                    ? Format("NotFound", keyword)
                    : Get("NoCategory");
                PendingEmptyResetBtn.Visibility = Visibility.Visible;
            }
            else
            {
                PendingEmptyTitle.Text = _lastScan.DbLoadFailed ? Get("NotChecked") : Get("SelectionEmpty");
                PendingEmptySubtitle.Text = _lastScan.DbLoadFailed
                    ? isRunning ? Format("BusyIndex", ClientName)
                        : Get("BadIndex")
                    : _lastScan.Actions.Count > 0 ? Get("ChooseLeft") : Get("FoundNothing");
                PendingEmptyResetBtn.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            TopItemsList.Visibility = Visibility.Visible;
            PendingEmptyState.Visibility = Visibility.Collapsed;
        }
    }

    private static List<string> CollectStandaloneWhitelistPrefixes(ScanResult scan)
    {
        var keepPrefixes = scan.WhitelistedPrefixes;
        var result = new List<string>();
        if (keepPrefixes.Count == 0) return result;

        var prefixList = new List<string>(keepPrefixes);
        var covered = new bool[prefixList.Count];
        Dictionary<string, int>? exact = null;
        List<int>? shortIndices = null;
        for (int i = 0; i < prefixList.Count; i++)
        {
            string p = prefixList[i];
            if (Perf.ParseCache.IsUuid(p.AsSpan()))
                (exact ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase))[p] = i;
            else
                (shortIndices ??= []).Add(i);
        }

        int remaining = prefixList.Count;
        void CheckIds(List<ProtectedConvView> items)
        {
            for (int i = 0; i < items.Count && remaining > 0; i++)
            {
                string id = items[i].FullId;
                if (exact != null && exact.TryGetValue(id, out int ei) && !covered[ei])
                {
                    covered[ei] = true;
                    remaining--;
                }
                if (shortIndices != null && remaining > 0)
                {
                    for (int j = 0; j < shortIndices.Count; j++)
                    {
                        int si = shortIndices[j];
                        if (!covered[si] && id.StartsWith(prefixList[si], StringComparison.OrdinalIgnoreCase))
                        {
                            covered[si] = true;
                            remaining--;
                        }
                    }
                }
            }
        }

        CheckIds(scan.KeptReusedSubagents);
        CheckIds(scan.ProtectedActiveUsers);

        if (remaining > 0)
        {
            for (int i = 0; i < prefixList.Count; i++)
                if (!covered[i]) result.Add(prefixList[i]);
        }
        return result;
    }

    private static int CountStandaloneWhitelistPrefixes(ScanResult scan)
        => scan.WhitelistedPrefixes.Count == 0 ? 0 : CollectStandaloneWhitelistPrefixes(scan).Count;

    private void RebuildProtectedVaultPanel(ScanResult scan)
    {
        var keepPrefixes = scan.WhitelistedPrefixes;
        static bool SameRows(VaultRow[] prior, List<ProtectedConvView> rows)
        {
            if (prior.Length != rows.Count) return false;
            for (int i = 0; i < prior.Length; i++)
                if (prior[i] != new VaultRow(rows[i])) return false;
            return true;
        }
        if (KeptReusedList.ItemsSource != null && ProtectedUsersList.ItemsSource != null
            && _lastPrefixes.SequenceEqual(keepPrefixes)
            && SameRows(_lastUsers, scan.ProtectedActiveUsers)
            && SameRows(_lastAgents, scan.KeptReusedSubagents)) return;

        var matcher = new CleanerEngine.WhitelistMatcher(keepPrefixes);

        var reusedSrc = new List<ProtectedConvView>(scan.KeptReusedSubagents);
        reusedSrc.Sort(static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        var reusedVms = new List<VaultItemVm>(reusedSrc.Count);
        for (int i = 0; i < reusedSrc.Count; i++)
            reusedVms.Add(BuildVaultItemVm(reusedSrc[i], matcher, isActiveUserSection: false));

        var activeSrc = new List<ProtectedConvView>(scan.ProtectedActiveUsers);
        activeSrc.Sort(static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        var activeVms = new List<VaultItemVm>(activeSrc.Count);
        for (int i = 0; i < activeSrc.Count; i++)
            activeVms.Add(BuildVaultItemVm(activeSrc[i], matcher, isActiveUserSection: true));

        // Show every saved rule, including those currently covering visible rows.
        var standaloneList = keepPrefixes.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        var standalonePrefixes = new List<VaultItemVm>(standaloneList.Count);
        foreach (var p in standaloneList)
        {
            standalonePrefixes.Add(new VaultItemVm
            {
                ShortId = p.Length > 8 ? p[..8] : p,
                FullId = p,
                Title = Get("Rules"),
                Detail = Guid.TryParseExact(p, "D", out _) ? Get("SingleRule") : Get("PrefixRule"),
                SizeBytes = 0,
                IsWhitelisted = true,
                IsStandalonePrefix = true,
                Tags = [new VaultTagVm { Text = Get("Manual"), IsPrimary = true }]
            });
        }

        ManualWhitelistSection.Visibility = standalonePrefixes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ManualWhitelistHeader.Text = Format("RulesCount", standalonePrefixes.Count);
        ManualWhitelistList.ItemsSource = standalonePrefixes;

        KeptReusedHeader.Text = Format("KeptCount", reusedVms.Count);
        KeptReusedList.ItemsSource = reusedVms;
        KeptReusedEmptyText.Visibility = reusedVms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        KeptReusedList.Visibility = reusedVms.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        KeptReusedRow.Height = reusedVms.Count == 0 ? GridLength.Auto : new GridLength(1, GridUnitType.Star);

        ProtectedUsersHeader.Text = Format("MainCount", activeVms.Count);
        ProtectedUsersList.ItemsSource = activeVms;
        ProtectedUsersEmptyText.Visibility = activeVms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ProtectedUsersList.Visibility = activeVms.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ProtectedUsersRow.Height = activeVms.Count == 0 ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        _lastUsers = scan.ProtectedActiveUsers.Select(static row => new VaultRow(row)).ToArray();
        _lastAgents = scan.KeptReusedSubagents.Select(static row => new VaultRow(row)).ToArray();
        _lastPrefixes = keepPrefixes.ToArray();

        int totalVault = reusedVms.Count + activeVms.Count + standalonePrefixes.Count;
        BadgeVaultCount.Text = totalVault.ToString();
        VaultStatsText.Text = Format("VaultStats", activeVms.Count, reusedVms.Count, keepPrefixes.Count);
    }

    private static VaultItemVm BuildVaultItemVm(ProtectedConvView item, in CleanerEngine.WhitelistMatcher matcher, bool isActiveUserSection)
    {
        bool whitelisted = item.IsWhitelisted || matcher.IsMatch(item.FullId);
        var tags = new List<VaultTagVm>();

        foreach (var raw in item.Badge.Split('·', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Equals("白名单", StringComparison.OrdinalIgnoreCase)) continue;
            // Omit redundant "主对话" tag directly under the "主对话" section header
            if (isActiveUserSection && raw.Equals("主对话", StringComparison.OrdinalIgnoreCase)) continue;
            tags.Add(new VaultTagVm { Text = Localize(raw), IsPrimary = false });
        }

        if (whitelisted)
            tags.Insert(0, new VaultTagVm { Text = Get("Listed"), IsPrimary = true });

        return new VaultItemVm
        {
            ShortId = item.ShortId,
            FullId = item.FullId,
            Title = item.Title == $"本地会话 {item.ShortId}" ? Localize(item.Title) : item.Title,
            Detail = Localize(item.Detail),
            SizeBytes = item.SizeBytes,
            IsWhitelisted = whitelisted,
            IsStandalonePrefix = false,
            Tags = tags
        };
    }

    // ==================== CONFIRMATION MODAL & LIVE EXECUTION ====================

    private void MissingCancel_Click(object sender, RoutedEventArgs e) => MissingOverlay.Visibility = Visibility.Collapsed;

    private string? _reviewedMarkerDigest;

    private async void InspectInterruptedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        try
        {
            var preview = await Task.Run(() =>
            {
                var summary = _engine.ReviewInterruption(false, null, out var digest);
                return (summary, digest);
            });
            _reviewedMarkerDigest = preview.digest;
            InterruptedDetailText.Text = Localize(preview.summary);
            InterruptedAckBtn.IsEnabled = preview.digest != null;
        }
        catch (Exception ex)
        {
            InterruptedDetailText.Text = Format("InterruptionError", Localize(ex.Message));
            InterruptedAckBtn.IsEnabled = false;
        }
        finally { SetBusy(false); }
        InterruptedOverlay.Visibility = Visibility.Visible;
        InterruptedCancelBtn.Focus();
    }

    private void InterruptedCancelBtn_Click(object sender, RoutedEventArgs e) => InterruptedOverlay.Visibility = Visibility.Collapsed;

    private async void InterruptedAckBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        InterruptedOverlay.Visibility = Visibility.Collapsed;
        try
        {
            var reviewed = _reviewedMarkerDigest ?? throw new IOException(Get("ReviewFirst"));
            _reviewedMarkerDigest = null;
            SetBusy(true);
            string summary;
            try { summary = await Task.Run(() => _engine.ReviewInterruption(true, reviewed, out _)); }
            finally { SetBusy(false); }
            AppendLog(Format("ResumeLog", summary));
            ShowToast(Get("SavedReport"), Get("Resumed"), showLogsAction: true);
            await RunScanAsync();
        }
        catch (Exception ex)
        {
            ShowToast(Get("ResumeFailed"), Localize(ex.Message), showLogsAction: true);
        }
    }

    private async void CleanBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _lastScan == null || ConfirmModalOverlay.IsVisible) return;

        var preview = _lastScan;
        var liveProcs = await Task.Run(_engine.LiveClients);
        if (preview != _lastScan) return;
        if (_lastScan == null || _isBusy || ConfirmModalOverlay.IsVisible) return;
        _liveProcesses = liveProcs;
        _wasAntigravityRunning = liveProcs.Count > 0;
        UpdateProcessLockBadge(liveProcs);

        var selectedCats = BuildSelectedCategorySet();
        var selectedActs = _lastScan.Actions.Where(a => selectedCats.Contains(DisplayGroup(a.Category))).ToList();
        if (selectedActs.Any(a => a.Category is CleanupCategory.DeletedTrees or CleanupCategory.IdleSubagents))
            selectedActs.AddRange(_lastScan.Actions.Where(a => a.Kind == ActionKind.DbRows));
        bool isRunning = liveProcs.Count > 0;
        _pendingConfirmUnlockedOnly = isRunning;
        _confirmedPreview = _lastScan;
        var files = selectedActs.Where(a => a.Kind != ActionKind.DbRows && (!isRunning || !a.RequiresOffline)).ToList();
        int selectedConversations = files.Where(a => a.Category is CleanupCategory.DeletedTrees or CleanupCategory.IdleSubagents)
            .Select(a => a.ConvId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        int keptChildren = _lastScan.KeptReusedSubagents.Count + _lastScan.TargetConvIdsForDb.Count - selectedConversations;
        ConfirmProtectedText.Text = Format("ProtectedCount", _lastScan.ProtectedActiveUsers.Count, keptChildren);
        _confirmFiles = files.Count;
        _confirmFileBytes = files.Sum(a => a.SizeBytes);
        ConfirmDeleteModePanel.Visibility = files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (isRunning)
        {
            ConfirmIconPath.Data = (Geometry)FindResource("Icon.TriangleAlert");
            ConfirmTitleText.Text = Format("BusyTitle", ClientName);
            ConfirmSubtitleText.Text = Get("BusySubtitle");

            ConfirmRunningAlert.Visibility = Visibility.Visible;
            ConfirmRunningHeadline.Text = Format("BusyCount", liveProcs.Count, ClientName);
            ConfirmRunningDesc.Text = _confirmFiles > 0
                ? Format("BusyCanClean", _confirmFiles, ClientName)
                : Format("BusyWait", ClientName);

            ConfirmSizeText.Text = Formatters.FormatSize(_confirmFileBytes);
            ConfirmItemsText.Text = Format("Unlocked", _confirmFiles, selectedActs.Count(a => a.Kind != ActionKind.DbRows));
            ConfirmBackupText.Text = Get("NoIndexChange");

            ConfirmCancelBtn.Content = Get("Cancel");
            ConfirmExecuteBtn.Style = (Style)FindResource("PrimaryButton");
            ConfirmExecuteBtn.Content = _confirmFiles > 0
                ? Get("Confirm")
                : Get("NoneAvailable");
            ConfirmExecuteBtn.IsEnabled = _confirmFiles > 0;
        }
        else
        {
            long bytes = selectedActs.Sum(a => a.SizeBytes);
            bool vacuumSelected = selectedActs.Any(a => a.Kind == ActionKind.DbRows);

            ConfirmIconPath.Data = (Geometry)FindResource("Icon.ShieldCheck");
            ConfirmTitleText.Text = Get("ConfirmTitle");
            ConfirmSubtitleText.Text = Get("ConfirmSubtitle");

            ConfirmRunningAlert.Visibility = Visibility.Collapsed;

            ConfirmSizeText.Text = Formatters.FormatSize(bytes);
            if (vacuumSelected && files.Count != 0 && bytes > _confirmFileBytes)
                ConfirmSubtitleText.Text = Format("Estimate", Formatters.FormatSize(_confirmFileBytes), Formatters.FormatSize(bytes - _confirmFileBytes));
            ConfirmItemsText.Text = Format("FileTotals", files.Count, files.Sum(a => a.FileCount));
            ConfirmBackupText.Text = vacuumSelected
                ? Get("BackupOnly")
                : _lastScan.DbLoadFailed
                    ? Get("NoIndex")
                    : Get("FilesOnly");

            ConfirmCancelBtn.Content = Get("Cancel");
            ConfirmExecuteBtn.Style = (Style)FindResource("PrimaryButton");
            ConfirmExecuteBtn.Content = Get("Confirm");
            ConfirmExecuteBtn.IsEnabled = selectedActs.Count > 0;
        }

        if (_focusedCategories.Count > 0 || !string.IsNullOrWhiteSpace(SearchTextBox.Text))
            ConfirmSubtitleText.Text = isRunning ? Get("FilterLocked")
                : Get("FilterAll");
        if (files.Any(a => _rowByCategory[DisplayGroup(a.Category)].IsOptIn))
            ConfirmSubtitleText.Text += Get("OptionalWarning");
        ModeRecycleRadio.IsChecked = true;
        ModePermanentRadio.IsChecked = false;
        UpdateDeleteModeHint();

        ConfirmModalOverlay.Visibility = Visibility.Visible;
        ConfirmCancelBtn.Focus();
    }

    private void ConfirmDeleteMode_Changed(object sender, RoutedEventArgs e)
        => UpdateDeleteModeHint();

    private void UpdateDeleteModeHint()
    {
        if (ConfirmDeleteModeHint == null) return;
        bool useRecycle = ModeRecycleRadio.IsChecked == true;
        if (ConfirmExecuteBtn != null && ConfirmExecuteBtn.IsEnabled && ConfirmSizeText != null)
            ConfirmExecuteBtn.Content = _confirmFiles == 0 ? Get("Optimize")
                : (useRecycle ? Get("RecycleAmount") : Get("DeleteAmount")) + Formatters.FormatSize(_confirmFileBytes);
        ConfirmDeleteModeHint.Text = useRecycle
            ? Get("RestoreHint")
            : Get("DeleteWarning");
    }

    private void ConfirmBackdrop_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => ConfirmModalOverlay.Visibility = Visibility.Collapsed;

    private void ConfirmCancelBtn_Click(object sender, RoutedEventArgs e)
        => ConfirmModalOverlay.Visibility = Visibility.Collapsed;

    private async void ConfirmExecuteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || ConfirmModalOverlay.Visibility != Visibility.Visible) return;
        bool useRecycleBin = ModePermanentRadio.IsChecked != true;

        ConfirmModalOverlay.Visibility = Visibility.Collapsed;
        await ExecuteCleanAsync(unlockedOnly: _pendingConfirmUnlockedOnly, useRecycleBin: useRecycleBin);
    }

    private async Task ExecuteCleanAsync(bool unlockedOnly, bool useRecycleBin)
    {
        // Only the confirmed start of a new cleanup supersedes the previous
        // successful receipt. Recovery/warning notifications are not receipts.
        if (_cleanupSuccessToast)
        {
            _cleanupSuccessToast = false;
            _toastTimer.Stop();
            ToastBanner.Visibility = Visibility.Collapsed;
        }
        var cleaningEngine = _engine;
        ResetCleanupPolish();
        SetBusy(true, unlockedOnly ? Get("CleaningUnlocked") : Get("CleaningSelected"));
        var pendingCapture = CapturePendingRows();

        ReviewLogBtn.Visibility = Visibility.Collapsed;
        ReviewHeadline.Text = Get("Cleaning");
        ReviewDetails.Text = Get("VerifyingNext");
        while (_pendingLogLines.TryDequeue(out _)) { }
        LogTextBox.Clear();
        _logLineCount = 0;
        UpdateLogBadge();
        _progressTailLines.Clear();
        ProgressLogTail.Text = "";

        ProgressTitleText.Text = unlockedOnly
            ? Get("CleaningUnlocked")
            : useRecycleBin ? Get("Recycling") : Get("CleaningSelected");
        CleanProgressBar.IsIndeterminate = true;
        CleanProgressBar.Value = 0;
        ProgressCounterText.Text = Get("PreparingClean");
        ProgressItemLabel.Text = Get("PreparingBackup");
        ProgressModalOverlay.Visibility = Visibility.Visible;
        ProgressModalOverlay.Focus();

        ApplyResult? result = null;
        string? errorMsg = null;

        try
        {
            var opts = BuildCurrentOptions(forceIncludeAllForScan: false, useRecycleBin: useRecycleBin);
            result = await Task.Run(() =>
            {
                var s = _confirmedPreview ?? throw new InvalidOperationException(Get("Reconfirm"));
                return _engine.Apply(
                    s,
                    opts,
                    unlockedOnly: unlockedOnly,
                    onLog: AppendLog,
                    onProgress: OnCleanProgress);
            });
        }
        catch (Exception ex)
        {
            errorMsg = ex.Message;
            AppendLog(Format("ExecuteError", ex));
        }
        finally
        {
            FlushPendingLogs();
            ProgressModalOverlay.Visibility = Visibility.Collapsed;
        }

        // The engine has completed file operations and target verification.
        // Refresh from real state concurrently without delaying any file work.
        var particleForegroundGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transition = AnimateVerifiedRowsAsync(pendingCapture, errorMsg == null ? result : null,
            () => particleForegroundGone.TrySetResult());
        _confirmedPreview = null;
        _confirmedRoots.Clear();
        if (_cleanupWindowClosed) { PendingAnnihilation.Cancel(); return; }
        bool verifiedFinish = errorMsg == null && result is { OkCount: > 0, Completion:
            CleanupCompletion.Complete or CleanupCompletion.CompleteWithUnrelatedLimitations };
        // A verified subset may shrink the real remaining capacity, but
        // its failure/recovery message must appear at full strength at once.
        bool verifiedCapacity = verifiedFinish || errorMsg == null && result is
            { Completion: CleanupCompletion.Partial, VerifiedVisualActions.Count: > 0 };
        (cleaningEngine == _desktopEngine ? _cliEngine : _desktopEngine).InvalidateSnapshot();
        SetBusy(false);
        await Task.WhenAll(RefreshTaskStatusAsync(), RunScanAsync(result?.Verification is { Error: null },
            afterTransition: transition, animateVerifiedCapacity: verifiedCapacity,
            particleForegroundGone: particleForegroundGone.Task));
        if (_cleanupWindowClosed || cleaningEngine != _engine) return;

        if (errorMsg != null)
        {
            ReviewDetails.ToolTip = null;
            _reviewText = () => { ReviewHeadline.Text = Get("NotFinished"); ReviewDetails.Text = Get("NotFinishedHint"); };
            _reviewText();
            ReviewLogBtn.Visibility = Visibility.Visible;
            ShowToast(Get("Unexpected"), errorMsg, showLogsAction: true);
        }
        else if (result != null)
        {
            bool latest = _lastScan != null, running = IsCurrentlyRunning, interrupted = _lastScan?.Interrupted == true;
            string time = $"{DateTime.Now:HH:mm}  ";
            ReadableCleanupResult RenderResult()
            {
                var review = ReadableCleanupResult.From(result, latest, unlockedOnly, running, interrupted);
                ReviewHeadline.Text = review.IsStopped ? review.Headline : time + review.Headline;
                ReviewDetails.Text = review.Details;
                ReviewDetails.ToolTip = review.Diagnostic;
                return review;
            }
            _reviewText = () => RenderResult();
            var current = RenderResult();
            bool showLogs = result.Completion is not (CleanupCompletion.Complete
                or CleanupCompletion.CompleteWithUnrelatedLimitations) || _lastScan?.Interrupted == true;
            ReviewLogBtn.Visibility = showLogs ? Visibility.Visible : Visibility.Collapsed;
            ShowToast(current.Headline, current.ToastBody, showLogsAction: showLogs, cleanupSuccess: !showLogs);
            if (verifiedFinish && _lastScan is { Interrupted: false }) RevealCleanupResult();
        }
    }

    private void OnCleanProgress(int done, int total, string label)
    {
        lock (_progressLock)
        {
            _pendingProgDone = done;
            _pendingProgTotal = total;
            _pendingProgLabel = label;
        }

        if (Interlocked.Exchange(ref _progressFlushScheduled, 1) == 0)
            Dispatcher.BeginInvoke(FlushCleanProgress, DispatcherPriority.Render);
    }

    private void FlushCleanProgress()
    {
        Interlocked.Exchange(ref _progressFlushScheduled, 0);
        int done, total;
        string label;
        lock (_progressLock)
        {
            done = _pendingProgDone;
            total = _pendingProgTotal;
            label = _pendingProgLabel;
        }

        if (total > 0)
        {
            CleanProgressBar.IsIndeterminate = false;
            double pct = Math.Clamp((double)done / total * 100.0, 0.0, 100.0);
            CleanProgressBar.Value = pct;
            ProgressCounterText.Text = $"{done} / {total} · {pct:0}%";
        }
        else
        {
            CleanProgressBar.IsIndeterminate = true;
            ProgressCounterText.Text = $"{done}";
        }

        if (!string.IsNullOrWhiteSpace(label))
            ProgressItemLabel.Text = LocalizeActionReason(label);
    }

    private void AppendLog(string line)
    {
        _pendingLogLines.Enqueue(line);
        if (Interlocked.Exchange(ref _logFlushScheduled, 1) == 0)
            Dispatcher.BeginInvoke(FlushPendingLogs, DispatcherPriority.Background);
    }

    private void FlushPendingLogs()
    {
        Interlocked.Exchange(ref _logFlushScheduled, 0);
        if (_pendingLogLines.IsEmpty) return;

        var sb = new StringBuilder(512);
        int added = 0;
        while (_pendingLogLines.TryDequeue(out var line))
        {
            sb.AppendLine(line);
            added++;
            _progressTailLines.Enqueue(line);
            while (_progressTailLines.Count > 4)
                _progressTailLines.Dequeue();
        }

        if (added > 0)
        {
            LogTextBox.AppendText(sb.ToString());
            LogTextBox.ScrollToEnd();
            _logLineCount += added;
            UpdateLogBadge();
            ProgressLogTail.Text = string.Join(Environment.NewLine, _progressTailLines);
        }

        if (!_pendingLogLines.IsEmpty && Interlocked.Exchange(ref _logFlushScheduled, 1) == 0)
            Dispatcher.BeginInvoke(FlushPendingLogs, DispatcherPriority.Background);
    }

    private void UpdateLogBadge()
    {
        BadgeLogCount.Text = _logLineCount > 0 ? _logLineCount.ToString() : "";
        BadgeLogCount.Visibility = _logLineCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        LogSummaryText.Text = _logLineCount > 0
            ? Format("LogCount", _logLineCount)
            : Get("LogEmpty");
    }

    // ==================== SCHEDULER POPOVER (ZERO MESSAGEBOX) ====================

    private async Task RefreshTaskStatusAsync()
    {
        try
        {
            var (st, schedState) = await Task.Run(() =>
                (SchedulerHelper.QueryTaskStatus(), SchedulerHelper.LoadState(_engine.SelfDir)));

            ApplyTaskStatusToUi(st, schedState, syncPopoverControls: true);
        }
        catch
        {
            _lastTaskStatus = null;
            TaskPillText.SetResourceReference(TextBlock.TextProperty, "Str.Unknown");
            TaskHint.SetResourceReference(TextBlock.TextProperty, "Str.ViewSettings");
        }
    }

    private void ApplyTaskStatusToUi(ScheduledTaskStatus st, SchedulerState? schedState, bool syncPopoverControls)
    {
        _lastTaskStatus = st;
        _lastSchedulerState = schedState;
        if (st.Installed && st.PointsToCurrentExe)
        {
            TaskPillText.Text = Format("Interval", st.IntervalDays);
            TaskHint.Text = Format("TaskIdle", st.IdleDays);
            PopStatusBadgeText.Text = Format("Enabled", LocalizeTaskState(st.State));
            PopStatusBadgeText.Foreground = (Brush)FindResource("Ink");
            PopUninstallBtn.IsEnabled = true;
            PopSaveBtn.Content = Get("UpdateTask");
        }
        else if (st.Installed)
        {
            TaskPillText.Text = Get("NeedsUpdate");
            TaskHint.Text = Get("OldPath");
            PopStatusBadgeText.Text = Get("OldTask");
            PopStatusBadgeText.Foreground = (Brush)FindResource("Ink");
            PopUninstallBtn.IsEnabled = true;
            PopSaveBtn.Content = Get("UseThis");
        }
        else
        {
            TaskPillText.Text = Get("Off");
            TaskHint.Text = Get("SetupAuto");
            PopStatusBadgeText.Text = Get("Disabled");
            PopStatusBadgeText.Foreground = (Brush)FindResource("Ink3");
            PopUninstallBtn.IsEnabled = false;
            PopSaveBtn.Content = Get("Enable");
        }

        if (schedState?.StateUnreadable == true)
        {
            TaskPillText.Text = Get("BadState");
            TaskHint.Text = Get("AutoPaused");
            LastCleanNoteText.Text = Get("SeeHistory");
        }
        else if (schedState != null)
        {
            LastCleanNoteText.Text = FormatLastCleanTimestamp(schedState.LastFullCleanAt);
        }

        if (!syncPopoverControls) return;

        int days = st.Installed ? st.IntervalDays : 7;
        PopInterval3.IsChecked = days == 3;
        PopInterval7.IsChecked = days != 3 && days != 14 && days != 30;
        PopInterval14.IsChecked = days == 14;
        PopInterval30.IsChecked = days == 30;

        _taskIdleDays = st.Installed ? Math.Clamp(st.IdleDays, 1, 365) : _idleDays;
        PopReuseValueText.Text = _taskIdleDays.ToString();

        bool taskRecycle = !st.Installed || st.UseRecycleBin;
        PopModeRecycle.IsChecked = taskRecycle;
        PopModePermanent.IsChecked = !taskRecycle;
    }

    private static string FormatLastCleanTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (DateTime.TryParseExact(trimmed, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
            || DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            return dt.Year == DateTime.Now.Year
                ? Format("LastShort", dt)
                : Format("LastFull", dt);
        }
        return Format("Last", trimmed);
    }

    private void SchedulerPillBtn_Click(object sender, RoutedEventArgs e)
    {
        PopFeedbackBanner.Visibility = Visibility.Collapsed;
        SchedulerPopoverOverlay.Visibility = SchedulerPopoverOverlay.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void SchedulerBackdrop_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => SchedulerPopoverOverlay.Visibility = Visibility.Collapsed;

    private void PopReuseMinus_Click(object sender, RoutedEventArgs e)
    {
        if (_taskIdleDays <= 1) return;
        _taskIdleDays--;
        PopReuseValueText.Text = _taskIdleDays.ToString();
    }

    private void PopReusePlus_Click(object sender, RoutedEventArgs e)
    {
        if (_taskIdleDays >= 365) return;
        _taskIdleDays++;
        PopReuseValueText.Text = _taskIdleDays.ToString();
    }

    private async void PopSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        int interval = PopInterval3.IsChecked == true ? 3
            : PopInterval14.IsChecked == true ? 14
            : PopInterval30.IsChecked == true ? 30
            : 7;
        bool useRecycle = PopModePermanent.IsChecked != true;

        PopSaveBtn.IsEnabled = false;
        PopUninstallBtn.IsEnabled = false;
        ShowPopoverFeedback(Get("Saving"));

        var (ok, msg) = await Task.Run(() =>
            SchedulerHelper.InstallOrUpdateTask(interval, _taskIdleDays, useRecycle));

        PopSaveBtn.IsEnabled = true;
        await RefreshTaskStatusAsync();
        if (IsEnglish) msg = ok ? Format("TaskSaved", interval, _taskIdleDays) : Localize(msg);
        ShowPopoverFeedback(msg);
        ShowToast(ok ? Get("Saved") : Get("EnableFailed"), msg);
    }

    private async void PopUninstallBtn_Click(object sender, RoutedEventArgs e)
    {
        PopSaveBtn.IsEnabled = false;
        PopUninstallBtn.IsEnabled = false;
        ShowPopoverFeedback(Get("Disabling"));

        var (ok, msg) = await Task.Run(SchedulerHelper.UninstallTask);

        PopSaveBtn.IsEnabled = true;
        await RefreshTaskStatusAsync();
        if (IsEnglish) msg = ok ? Get("TaskRemoved") : Localize(msg);
        ShowPopoverFeedback(msg);
        ShowToast(ok ? Get("AutoOff") : Get("DisableFailed"), msg);
    }

    private void ShowPopoverFeedback(string message)
    {
        PopFeedbackBanner.Visibility = Visibility.Visible;
        PopFeedbackText.Text = message;
    }

    // ==================== WHITELIST QUICK ACTIONS (ZERO MESSAGEBOX) ====================

    private async void QuickWhitelistItemBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (sender is not Button { Tag: InspectorActionVm vm } || string.IsNullOrWhiteSpace(vm.ConvId))
            return;

        bool ok = await Task.Run(() => _engine.AddToKeepList(vm.ConvId));
        if (ok)
        {
            ShowToast(Get("Kept"),
                Get("KeptHint"));
            await ReevaluateOrScanAsync();
        }
        else
        {
            ShowToast(Get("NotSaved"), Format("WriteFailed", _engine.KeepFilePath));
        }
    }

    private async void VaultWhitelistToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (sender is not Button { Tag: VaultItemVm vm }) return;

        bool ok;
        if (vm.IsWhitelisted)
        {
            ok = await Task.Run(() => _engine.RemoveExactReviewKeepRule(vm.FullId));
            if (ok) _confirmedRoots.Clear();
            ShowToast(ok ? Get("Removed") : Get("NotRemoved"),
                ok ? Get("RemovedHint") : Get("NotRemovedHint"));
        }
        else
        {
            ok = await Task.Run(() => _engine.AddToKeepList(vm.FullId));
            ShowToast(ok ? Get("Kept") : Get("KeepFailed"),
                ok ? Get("UntilRemoved") : Get("RuleFailed"));
        }

        if (ok)
            await ReevaluateOrScanAsync();
    }

    // ==================== INLINE MONOCHROME TOAST ====================

    private void ShowToast(string title, string body, bool showLogsAction = false, bool cleanupSuccess = false)
    {
        _cleanupSuccessToast = cleanupSuccess;
        ResetCleanupResultReveal();
        ToastTitleText.Text = title;
        ToastBodyText.Text = body;
        ToastActionBtn.Visibility = showLogsAction ? Visibility.Visible : Visibility.Collapsed;

        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ToastCloseBtn_Click(object sender, RoutedEventArgs e)
    {
        _toastTimer.Stop();
        ToastBanner.Visibility = Visibility.Collapsed;
    }

    private void ToastActionBtn_Click(object sender, RoutedEventArgs e)
    {
        _toastTimer.Stop();
        ToastBanner.Visibility = Visibility.Collapsed;
        TabLogs.IsChecked = true;
    }

    // ==================== THEME, CHROME & INTERACTION HANDLERS ====================

    private Action? _reviewText;

    private void LanguageToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyLanguage(!IsEnglish);
        _prefs.Language = IsEnglish ? "en-US" : "zh-CN";
        _prefs.Save(_engine.SelfDir);
        SyncThemeToggleGlyph();
        UpdateDeleteModeHint();
        UpdateLogBadge();
        ToastBanner.Visibility = Visibility.Collapsed;
        if (ProfileSwitch.Visibility == Visibility.Visible) PopTaskDetailText.Text = Get("BothProfiles");
        if (_lastTaskStatus != null) ApplyTaskStatusToUi(_lastTaskStatus, _lastSchedulerState, false);
        if (_reviewText != null) _reviewText();
        else
        {
            ReviewHeadline.Text = Get("ReviewHint");
            ReviewDetails.Text = Get("RecycleHint");
        }
        InitCategoryRows();
        _lastTooltipScan = null;
        ProtectedUsersList.ItemsSource = null;
        Array.Clear(_inspectorItems);
        ApplyScanToUi();
        if (_isBusy) HeroSummaryText.Text = Get("Scanning");
    }

    private void ThemeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        PendingAnnihilation.Cancel();
        StopCleanupPolish();
        ResetCleanupResultReveal();
        _prefs.IsDarkTheme = !_prefs.IsDarkTheme;
        ThemeManager.ApplyTheme(_prefs.IsDarkTheme, this);
        _prefs.SaveAsync(_engine.SelfDir);

        SyncThemeToggleGlyph();

        UpdateProcessLockBadge(_liveProcesses);
        if (_lastTaskStatus != null)
            ApplyTaskStatusToUi(_lastTaskStatus, _lastSchedulerState, syncPopoverControls: false);

        if (_lastScan != null && !_isReclaimAnimating)
        {
            var selectedCats = BuildSelectedCategorySet();
            RebuildAnatomyBar(selectedCats, _lastScan.ActiveProtectedTotalBytes);
            UpdateCleanButtonState();
        }
    }

    private void SyncThemeToggleGlyph()
    {
        ThemeMoonIcon.Visibility = _prefs.IsDarkTheme ? Visibility.Collapsed : Visibility.Visible;
        ThemeSunIcon.Visibility = _prefs.IsDarkTheme ? Visibility.Visible : Visibility.Collapsed;
        ThemeToggleBtn.ToolTip = _prefs.IsDarkTheme ? Get("ToLight") : Get("ToDark");
    }

    private void UpdateWindowMaximizedState()
    {
        bool isMax = WindowState == WindowState.Maximized;
        WindowRootBorder.Padding = isMax ? new Thickness(7) : new Thickness(0);
        MaximizeGlyph.Visibility = isMax ? Visibility.Collapsed : Visibility.Visible;
        RestoreGlyph.Visibility = isMax ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MinBtn_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaxRestoreBtn_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
        => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (ProgressModalOverlay.IsVisible) return;
        if (InterruptedOverlay.IsVisible)
        {
            if (e.Key == Key.Escape) { InterruptedOverlay.Visibility = Visibility.Collapsed; e.Handled = true; }
            return;
        }
        if (MissingOverlay.IsVisible)
        {
            if (e.Key == Key.Escape) { MissingOverlay.Visibility = Visibility.Collapsed; e.Handled = true; }
            return;
        }
        if (e.Key != Key.Escape && (ConfirmModalOverlay.IsVisible || SchedulerPopoverOverlay.IsVisible)) return;
        if (e.Key == Key.Escape)
        {
            if (ConfirmModalOverlay.Visibility == Visibility.Visible)
            {
                ConfirmModalOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (SchedulerPopoverOverlay.Visibility == Visibility.Visible)
            {
                SchedulerPopoverOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (!string.IsNullOrEmpty(SearchTextBox.Text))
            {
                SearchTextBox.Clear();
                e.Handled = true;
            }
            else if (_focusedCategories.Count > 0)
            {
                ClearCategoryFilter();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.F5 && !_isBusy)
        {
            _ = RunScanAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            TabTopFiles.IsChecked = true;
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
            e.Handled = true;
        }
    }

    private void SetBusy(bool busy, string? statusText = null)
    {
        _isBusy = busy;
        MissingBtn.IsEnabled = !busy;
        InspectInterruptedBtn.IsEnabled = !busy;
        DefaultCategoriesList.IsEnabled = !busy;
        OptInCategoriesList.IsEnabled = !busy;
        RescanBtn.IsEnabled = !busy;
        ReuseMinusBtn.IsEnabled = !busy;
        ReusePlusBtn.IsEnabled = !busy;
        SchedulerPillBtn.IsEnabled = !busy;
        if (busy)
        {
            CleanBtn.IsEnabled = false;
            if (!string.IsNullOrEmpty(statusText))
                HeroSummaryText.Text = statusText;
        }
        else
        {
            UpdateCleanButtonState();
        }
    }

    private void CategoryCheckBox_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        // Let CheckBox toggle normally; row click handler ignores clicks originating inside CheckBox
    }

    private void CategoryCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiInitialized || _lastScan == null || _isReclaimAnimating) return;
        if (ComputeSelectionMask() == _lastRenderedSelectionMask) return;
        RecalculateSelectionSummary();
    }

    private void ManifestRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (IsDescendantOf<CheckBox>(e.OriginalSource as DependencyObject))
            return;
        if (sender is FrameworkElement { DataContext: ManifestRowVm row })
            ToggleCategoryFocus(row.Category);
    }

    private void ManifestRow_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isReclaimAnimating) return;
        if (sender is FrameworkElement { DataContext: ManifestRowVm row }
            && _anatomyBlockMap.TryGetValue(row.Category, out var visual))
        {
            bool isFocused = visual.Segment.MergedRows.Any(r => _focusedCategories.Contains(r.Category));
            ApplyBlockFocusVisual(visual, isFocused, isDimmed: false, isHovered: true);
        }
    }

    private void ManifestRow_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isReclaimAnimating) return;
        if (sender is FrameworkElement { DataContext: ManifestRowVm row }
            && _anatomyBlockMap.TryGetValue(row.Category, out var visual))
        {
            bool isFocused = visual.Segment.MergedRows.Any(r => _focusedCategories.Contains(r.Category));
            bool isDimmed = _focusedCategories.Count > 0 && !isFocused;
            ApplyBlockFocusVisual(visual, isFocused, isDimmed, isHovered: false);
        }
    }

    private static bool IsDescendantOf<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void PanelProtected_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep the lists independently scrollable, with at least one visible
        // conversation in each even when a warning takes up the top row.
        bool shortPanel = e.NewSize.Height < 260;
        VaultStatsText.Visibility = shortPanel ? Visibility.Collapsed : Visibility.Visible;
        ManualWhitelistList.MaxHeight = Math.Clamp(e.NewSize.Height - (shortPanel ? 215 : 248), 36, 140);
    }

    private void ManifestScroll_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateManifestHeight();

    private void UpdateManifestHeight()
    {
        if (ManifestScroll.ActualHeight <= 0) return;
        double missing = MissingBtn.Visibility == Visibility.Visible ? MissingBtn.ActualHeight + MissingBtn.Margin.Bottom : 0;
        double available = ManifestScroll.ActualHeight - OptInHeaderRow.Height - OptInHeaderRow.Margin.Top - missing;
        double height = Math.Clamp(Math.Floor(available / Math.Max(1, _defaultRows.Count)), 40, 64);
        if (!Equals(Resources["ManifestRowHeight"], height)) Resources["ManifestRowHeight"] = height;
    }

    private void OptInHeader_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)) return;
        e.Handled = true;
        ToggleOptInSection();
    }

    private void OptInHeader_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ToggleOptInSection();

    private void ToggleOptInSection()
    {
        _prefs.OptInExpanded = !_prefs.OptInExpanded;
        _prefs.SaveAsync(_engine.SelfDir);
        ApplyOptInExpandedVisual();
        if (_prefs.OptInExpanded) ManifestScroll.ScrollToEnd();
        else ManifestScroll.ScrollToTop();
    }

    private void ApplyOptInExpandedVisual()
    {
        OptInCategoriesList.Visibility = _prefs.OptInExpanded ? Visibility.Visible : Visibility.Collapsed;
        OptInChevron.Data = (Geometry)FindResource(_prefs.OptInExpanded ? "Icon.ChevronDown" : "Icon.ChevronRight");
    }

    private async void ReuseMinusBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_idleDays <= 1 || _isBusy) return;
        _idleDays--;
        _prefs.IdleDays = _idleDays;
        _prefs.SaveAsync(_engine.SelfDir);
        ReuseValueText.Text = _idleDays.ToString();
        await ReevaluateOrScanAsync();
    }

    private async void ReusePlusBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_idleDays >= 365 || _isBusy) return;
        _idleDays++;
        _prefs.IdleDays = _idleDays;
        _prefs.SaveAsync(_engine.SelfDir);
        ReuseValueText.Text = _idleDays.ToString();
        await ReevaluateOrScanAsync();
    }

    private void InspectorTab_Changed(object sender, RoutedEventArgs e)
    {
        if (PanelTopFiles == null) return;
        bool isTop = TabTopFiles.IsChecked == true;
        bool isProt = TabProtected.IsChecked == true;
        bool isLogs = TabLogs.IsChecked == true;

        PanelTopFiles.Visibility = isTop ? Visibility.Visible : Visibility.Collapsed;
        PanelProtected.Visibility = isProt ? Visibility.Visible : Visibility.Collapsed;
        PanelLogs.Visibility = isLogs ? Visibility.Visible : Visibility.Collapsed;

        SearchBoxHost.Visibility = isTop ? Visibility.Visible : Visibility.Collapsed;
        VaultHeaderActions.Visibility = isProt ? Visibility.Visible : Visibility.Collapsed;
        LogsHeaderActions.Visibility = isLogs ? Visibility.Visible : Visibility.Collapsed;

        if (isProt && _vaultDirty && _lastScan != null)
        {
            RebuildProtectedVaultPanel(_lastScan);
            _vaultDirty = false;
        }
    }

    private void VaultSummaryBtn_Click(object sender, RoutedEventArgs e)
        => TabProtected.IsChecked = true;

    private void FilterClearBtn_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        if (!string.IsNullOrEmpty(SearchTextBox.Text))
        {
            _suppressSearchRefresh = true;
            try
            {
                SearchTextBox.Clear();
            }
            finally
            {
                _suppressSearchRefresh = false;
            }
        }
        SearchClearBtn.Visibility = Visibility.Collapsed;
        ClearCategoryFilter();
    }

    private void ClearCategoryFilter()
    {
        _focusedCategories.Clear();
        foreach (var row in _allRows)
            row.IsFocused = false;

        if (_lastScan != null)
            UpdateAnatomyFocusVisuals();

        RefreshInspectorPendingList();
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiInitialized || _suppressSearchRefresh) return;

        string text = SearchTextBox.Text;
        SearchClearBtn.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;

        if (string.IsNullOrEmpty(text))
        {
            _searchDebounceTimer.Stop();
            RefreshInspectorPendingList();
            return;
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void SearchClearBtn_Click(object sender, RoutedEventArgs e)
        => SearchTextBox.Clear();

    private async void RescanBtn_Click(object sender, RoutedEventArgs e)
        => await RunScanAsync();

    private void TopItemsList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.OriginalSource is Button) return;
        if (TopItemsList.SelectedItem is InspectorActionVm { CanLocate: true } vm)
        {
            LocateInExplorer(vm.TargetPath);
            e.Handled = true;
        }
    }

    private void TopItemsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IsDescendantOf<Button>(e.OriginalSource as DependencyObject))
            return;
        if (TopItemsList.SelectedItem is InspectorActionVm vm)
            LocateInExplorer(vm.TargetPath);
    }

    private void LocateItemBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: InspectorActionVm vm })
            LocateInExplorer(vm.TargetPath);
    }

    private void LocateInExplorer(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            else
                ShowToast(Get("Gone"), Get("GoneHint"));
        }
        catch { }
    }

    private void OpenKeepFileBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(_engine.KeepFilePath))
                File.WriteAllText(_engine.KeepFilePath, Get("KeepComment"), Encoding.UTF8);
            Process.Start(new ProcessStartInfo(_engine.KeepFilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast(Get("OpenFailed"), ex.Message);
        }
    }

    private void CopyLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(LogTextBox.Text))
            {
                ShowToast(Get("NoLogs"), Get("LogHelp"));
                return;
            }
            Clipboard.SetText(LogTextBox.Text);
            ShowToast(Get("Copied"), Format("CopiedCount", _logLineCount));
        }
        catch (Exception ex)
        {
            ShowToast(Get("CopyFailed"), ex.Message);
        }
    }

    private void OpenLogsDirBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = System.IO.Path.Combine(_engine.SelfDir, "logs");
            Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        }
        catch (Exception ex)
        {
            ShowToast(Get("FolderFailed"), ex.Message);
        }
    }

    private sealed class AnatomySegment
    {
        public CleanupCategory? Category { get; init; }
        public ManifestRowVm? Row { get; init; }
        public required List<ManifestRowVm> MergedRows { get; init; }
        public required string ShortName { get; init; }
        public required string FullName { get; init; }
        public required long Bytes { get; init; }
        public required string CountSummary { get; init; }
        public required bool IsSelected { get; init; }
        public required bool IsVault { get; init; }
        public required bool IsMerged { get; init; }

        public bool ContainsCategory(CleanupCategory cat)
        {
            if (Category == cat) return true;
            foreach (var r in MergedRows)
            {
                if (r.Category == cat) return true;
            }
            return false;
        }
    }

    private sealed record AnatomyBlockVisual(Border Block, Border BgLayer, Border FocusOverlay, AnatomySegment Segment,
        double PlannedX, double PlannedWidth);
}

public sealed class MissingNoticeConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string notice) return "";
        var parts = notice.Split(" · ", 2);
        return parameter is "Action" ? parts.ElementAtOrDefault(1) ?? "" : parts[0];
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
