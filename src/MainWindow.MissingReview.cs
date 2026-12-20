using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AntigravityCleaner.Ui;

using static AntigravityCleaner.Ui.UiText;

namespace AntigravityCleaner;

public partial class MainWindow
{
    private readonly HashSet<string> _reviewDeferred = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reviewDraftDeferred = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reviewDraftProtected = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reviewDraftSelected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CheckBox> _reviewBoxes = new(StringComparer.OrdinalIgnoreCase);
    private ScanResult? _reviewScan;
    private bool _reviewSaving;

    private void RefreshMissingReviewEntry(ScanResult scan)
    {
        _confirmedRoots.IntersectWith(scan.MissingRoots.Select(g => g.RootId));
        _confirmedRoots.ExceptWith(_reviewDeferred);
        MissingBtn.Visibility = scan.MissingRoots.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        string action = _confirmedRoots.Count == 0 ? Get("Early") : Format("GroupsChecked", _confirmedRoots.Count);
        MissingBtn.Content = Format("MissingGroups", scan.MissingRoots.Count, _idleDays, action);
        MissingBtn.ToolTip = Get("MissingTip");
        AutomationProperties.SetHelpText(MissingBtn, (string)MissingBtn.ToolTip);
    }

    private void MissingReviewOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_lastScan is null || _isBusy || _reviewSaving) return;
        _reviewScan = _lastScan;
        MissingReviewHint.Text = Format("MissingHint", _idleDays, _idleDays);
        _reviewDraftProtected.Clear();
        _reviewDraftDeferred.Clear();
        _reviewDraftDeferred.UnionWith(_reviewDeferred);
        _reviewDraftSelected.Clear();
        if (MissingReviewPresentation.CanReview(_reviewScan))
            foreach (var g in _reviewScan.MissingRoots)
                if (g.ConfirmedThisScan && _confirmedRoots.Contains(g.RootId) && !_reviewDraftDeferred.Contains(g.RootId))
                    _reviewDraftSelected.Add(g.RootId);
        RenderReview();
        MissingOverlay.Visibility = Visibility.Visible;
        MissingCancel.Focus();
    }

    private static TextBlock ReviewText(string text, double size = 12, bool strong = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal };
        block.SetResourceReference(TextBlock.ForegroundProperty, strong ? "Ink" : "Ink2");
        return block;
    }

    private Button ReviewButton(string title, string role, string hint, RoutedEventHandler click)
    {
        var btn = new Button { Content = title, Margin = new Thickness(0, 3, 8, 2), ToolTip = hint };
        btn.SetResourceReference(StyleProperty, "InlineActionButton");
        AutomationProperties.SetAutomationId(btn, "MissingReview" + role);
        AutomationProperties.SetHelpText(btn, hint);
        btn.Click += click;
        return btn;
    }

    private void RenderReview(int limit = 20)
    {
        if (_reviewScan is not { } scan) return;
        MissingList.Children.Clear();
        _reviewBoxes.Clear();
        var groups = scan.MissingRoots.OrderByDescending(g => g.Bytes).ThenBy(g => g.RootId, StringComparer.OrdinalIgnoreCase).ToArray();
        for (int i = 0; i < Math.Min(limit, groups.Length); i++)
            MissingList.Children.Add(ReviewCard(groups[i], i + 1, limit));
        if (limit < groups.Length)
            MissingList.Children.Add(ReviewButton(Format("MoreGroups", groups.Length - limit), "MoreGroups", Get("MoreGroupsHint"),
                (_, _) => RenderReview(limit + 20)));
        RefreshReviewSummary();
    }

    private static Expander ReviewExpander(string header)
    {
        var exp = new Expander { Header = header, FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        exp.SetResourceReference(Control.ForegroundProperty, "Ink");
        return exp;
    }

    private Border ReviewCard(MissingRoot g, int n, int limit)
    {
        var inner = new StackPanel();
        bool deferred = _reviewDraftDeferred.Contains(g.RootId), protecting = _reviewDraftProtected.Contains(g.RootId);
        string heading = MissingReviewPresentation.Title(g, n);
        if (deferred || protecting)
            inner.Children.Add(ReviewText(heading, 13, true));
        else
        {
            var content = ReviewText(heading, 13, true);
            content.MaxWidth = 490;
            var check = new CheckBox { Content = content, Tag = g.RootId, IsChecked = _reviewDraftSelected.Contains(g.RootId),
                IsEnabled = _reviewScan is { } s && MissingReviewPresentation.CanReview(s) };
            AutomationProperties.SetAutomationId(check, "MissingReviewGroup");
            AutomationProperties.SetName(check, Get("EarlyLabel") + heading);
            check.ToolTip = Get("SelectTip");
            _reviewBoxes[g.RootId] = check;
            void Toggle(object sender, RoutedEventArgs args)
            {
                if (_reviewSaving) return;
                if (check.IsChecked == true) _reviewDraftSelected.Add(g.RootId); else _reviewDraftSelected.Remove(g.RootId);
                RefreshReviewSummary();
            }
            check.Checked += Toggle;
            check.Unchecked += Toggle;
            inner.Children.Add(check);
        }
        string summary = Format("GroupSummary", g.Children, Formatters.FormatSize(g.Bytes));
        if (g.ReviewMembers.Length > 0)
            summary += Format("ActiveAt", g.ReviewMembers.Max(m => m.LastActivityUtc).ToLocalTime());
        var meta = ReviewText(summary);
        meta.Margin = new Thickness(0, 4, 0, 2);
        inner.Children.Add(meta);
        var tools = new WrapPanel();
        var exp = ReviewExpander(Get("ShowSubs"));
        exp.Margin = new Thickness(0, 3, 0, 2);
        AutomationProperties.SetAutomationId(exp, "MissingReviewDetails");
        exp.Expanded += (_, e) => { if (e.OriginalSource == exp && exp.Content == null) exp.Content = BuildMissingReviewDetails(g); };
        inner.Children.Add(exp);
        if (deferred || protecting)
            tools.Children.Add(ReviewButton(deferred ? Get("Unskip") : Get("Unprotect"), "Resume", Get("ResetGroup"),
                (_, _) => { _reviewDraftProtected.Remove(g.RootId); _reviewDraftDeferred.Remove(g.RootId); RenderReview(limit); }));
        else
        {
            tools.Children.Add(ReviewButton(Get("Skip"), "KeepForSession", Get("SkipHint"),
                (_, _) => { _reviewDraftSelected.Remove(g.RootId); _reviewDraftDeferred.Add(g.RootId); RenderReview(limit); }));
            if (Guid.TryParseExact(g.RootId, "D", out _))
                tools.Children.Add(ReviewButton(Get("AddRule"), "AlwaysProtect", Get("ProtectGroup"),
                    (_, _) => { _reviewDraftSelected.Remove(g.RootId); _reviewDraftProtected.Add(g.RootId); RenderReview(limit); }));
        }
        inner.Children.Add(tools);
        var card = new Border { Child = inner, Padding = new Thickness(10, 7, 10, 6), CornerRadius = new CornerRadius(5),
            Margin = new Thickness(0, 1, 2, 5), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        return card;
    }

    private StackPanel BuildMissingReviewDetails(MissingRoot g)
    {
        var panel = new StackPanel { Margin = new Thickness(16, 4, 0, 3) };
        int next = 0;
        var members = new StackPanel { Margin = new Thickness(0, 4, 0, 3) };
        void ShowPage()
        {
            int end = Math.Min(next + 15, g.ReviewMembers.Length);
            while (next < end)
            {
                var m = g.ReviewMembers[next++];
                string name = MissingReviewPresentation.MemberName(m, next);
                string? agent = MissingReviewPresentation.Label(m.AgentName);
                if (agent != null && agent != name) name += " · " + agent;
                if (m.Step is int step && name != Format("Step", step)) name += Format("StepSuffix", step);
                members.Children.Add(ReviewText($"{next}. {name} · {m.LastActivityUtc.ToLocalTime():yyyy-MM-dd HH:mm}"));
            }
            if (next < g.ReviewMembers.Length)
                members.Children.Add(ReviewButton(Format("MoreMembers", g.ReviewMembers.Length-next), "MoreMembers", Get("MoreHint"), (o, _) =>
                { members.Children.Remove((UIElement)o); ShowPage(); }));
        }
        ShowPage();
        panel.Children.Add(members);
        panel.Children.Add(ReviewText(Get("ParentId") + g.RootId));
        return panel;
    }

    private void MissingReviewClear_Click(object sender, RoutedEventArgs e)
    {
        if (_reviewSaving) return;
        _reviewDraftSelected.Clear();
        foreach (var check in _reviewBoxes.Values) check.IsChecked = false;
        RefreshReviewSummary();
    }

    private void RefreshReviewSummary()
    {
        if (_reviewScan is not { } s) return;
        var selected = s.MissingRoots.Where(g => _reviewDraftSelected.Contains(g.RootId)).ToArray();
        int deferred = s.MissingRoots.Count(g => _reviewDraftDeferred.Contains(g.RootId));
        MissingSelection.Text = !MissingReviewPresentation.CanReview(s) ? Get("RescanFirst")
            : selected.Length == 0 ? Get("NoEarly")
            : Format("GroupTotals", selected.Length, selected.Sum(g => (long)g.Children), Formatters.FormatSize(selected.Sum(g => g.Bytes)));
        if (deferred > 0) MissingSelection.Text += Format("Deferred", deferred);
        if (_reviewDraftProtected.Count > 0) MissingSelection.Text += Format("ProtectedGroups", _reviewDraftProtected.Count);
    }

    private async void MissingReviewApply_Click(object sender, RoutedEventArgs e)
    {
        if (_reviewSaving || _isBusy || _reviewScan is not { } shown) return;
        if (!ReferenceEquals(shown, _lastScan))
        {
            MissingOverlay.Visibility = Visibility.Collapsed;
            ShowToast(Get("Changed"), Get("Reopen"));
            return;
        }
        var protect = shown.MissingRoots.Where(g => _reviewDraftProtected.Contains(g.RootId)
            && Guid.TryParseExact(g.RootId, "D", out _)).Select(g => g.RootId).ToArray();
        var eligible = MissingReviewPresentation.CanReview(shown)
            ? shown.MissingRoots.Where(g => _reviewDraftSelected.Contains(g.RootId)
                && !_reviewDraftDeferred.Contains(g.RootId) && !_reviewDraftProtected.Contains(g.RootId)).Select(g => g.RootId).ToArray()
            : Array.Empty<string>();
        int written = 0;
        bool protectionsOk = true;
        _reviewSaving = true;
        SetBusy(true);
        try
        {
            MissingOverlay.Visibility = Visibility.Collapsed;
            // Old grants are revoked even if writing a desired protection fails.
            _confirmedRoots.Clear();
            _reviewDeferred.Clear();
            _reviewDeferred.UnionWith(_reviewDraftDeferred);
            foreach (var root in protect)
            {
                bool ok = false;
                try { ok = await Task.Run(() => _engine.AddToKeepList(root)); }
                catch (Exception) { /* fail closed, report a partial save */ }
                if (ok) written++;
                else { protectionsOk = false; _reviewDeferred.Add(root); }
            }
            if (protectionsOk) _confirmedRoots.UnionWith(eligible);
        }
        finally { _reviewSaving = false; SetBusy(false); }

        // Standard full scan verifies exact membership/fresh evidence; no authorization is passed to scheduled mode.
        await RunScanAsync();
        if (!protectionsOk)
        {
            ShowToast(Get("PartialSave"), Format("PartialProtect", written, protect.Length));
            return;
        }
        if (_confirmedRoots.Count > 0 && _lastScan != null)
        {
            _rowByCategory[CleanupCategory.DeletedTrees].IsSelected = true;
            ClearCategoryFilter();
            ToggleCategoryFocus(CleanupCategory.DeletedTrees);
        }
        if (written > 0)
            ShowToast(Format("GroupsSaved", written), Get("UndoGroups"));
    }

    private async void MissingReviewRemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || sender is not Button { Tag: VaultItemVm vm } button || !vm.IsStandalonePrefix) return;
        if (Guid.TryParseExact(vm.FullId, "D", out _))
        {
            await RevokeExactReviewRuleAsync(vm.FullId);
            return;
        }

        // A prefix is deliberately shared: clicking one rule must not silently unprotect several sessions.
        var shown = _lastScan;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.SetResourceReference(Control.BackgroundProperty, "Bg");
        menu.SetResourceReference(Control.ForegroundProperty, "Ink");
        AutomationProperties.SetName(menu, Get("ConfirmRule"));
        var explanation = ReviewText(Format("SharedRule", vm.FullId), 12);
        explanation.MaxWidth = 320;
        var description = new MenuItem { Header = explanation, Focusable = false, IsHitTestVisible = false };
        var keep = new MenuItem { Header = Get("KeepRule") };
        var revoke = new MenuItem { Header = Get("Revoke") };
        AutomationProperties.SetAutomationId(keep, "MissingReviewKeepSharedRule");
        AutomationProperties.SetAutomationId(revoke, "MissingReviewRevokeSharedRule");
        keep.Click += (_, _) => menu.IsOpen = false;
        revoke.Click += async (_, _) =>
        {
            menu.IsOpen = false;
            if (_isBusy || !ReferenceEquals(shown, _lastScan))
            {
                ShowToast(Get("Changed"), Get("NoRemoval"));
                return;
            }
            await RevokeExactReviewRuleAsync(vm.FullId);
        };
        menu.Items.Add(description);
        menu.Items.Add(keep);
        menu.Items.Add(revoke);
        menu.Opened += (_, _) => keep.Focus();
        menu.IsOpen = true; // Escape, outside click, or the default focused Cancel leaves protection intact.
    }

    private async Task RevokeExactReviewRuleAsync(string rule)
    {
        if (_isBusy) return;
        bool ok;
        SetBusy(true);
        try { ok = await Task.Run(() => _engine.RemoveExactReviewKeepRule(rule)); }
        finally { SetBusy(false); }
        if (!ok)
        {
            ShowToast(Get("RuleRemovalFailed"), Get("RuleChanged"));
            return;
        }
        _confirmedRoots.Clear();
        await RunScanAsync();
        ShowToast(Get("RuleRemoved"), Get("OtherRules"));
    }
}