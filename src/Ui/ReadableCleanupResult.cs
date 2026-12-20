using AntigravityCleaner.Recovery;

using static AntigravityCleaner.Ui.UiText;

namespace AntigravityCleaner.Ui;

// User-facing labels only. Counts never stand in for the engine's target proof.
internal readonly record struct ReadableCleanupResult(string Headline, string Details, string ToastBody, string Diagnostic, bool IsStopped)
{
    internal static ReadableCleanupResult From(ApplyResult result, bool hasLatestScan, bool unlockedOnly,
        bool clientRunning = false, bool interrupted = false)
    {
        var original = ReviewPresentation.From(result, hasLatestScan, unlockedOnly);
        string recheck = clientRunning ? Get("QuitFirst") : Get("CheckLog");
        var (headline, next) = original.Headline switch
        {
            "清理完成" => (Get("Completed"), result.Completion == CleanupCompletion.CompleteWithUnrelatedLimitations
                ? Get("OtherLimitations") : ""),
            "清理部分完成" => (Get("Partial"), interrupted
                ? Get("PartialStop")
                : Get("CheckPending")),
            "清理失败，已中止" or "清理已中止" => (Get("Halted"), Get("LogFirst")),
            "部分项目清理失败" => (Get("SomeFailed"), Get("SeeFailures")),
            "清理失败" => (Get("Failed"), Get("CheckAgain")),
            "复扫未能全部核实" => (Get("Unverified"), recheck),
            "复扫发现原目标仍存在" => (Get("FilesRemain"), Get("CheckFiles")),
            "复扫发现索引仍有残留" => (Get("IndexRemains"), Get("CheckIndex")),
            "部分执行，仍有跳过或延后项" => (Get("PartialDone"), Get("CheckSkipped")),
            "复扫仍有待清项，索引受限" => (Get("PendingLimited"), recheck),
            "原目标已核实，仍有待清项" => (Get("OtherPending"), Get("Outside")),
            "已核实文件，索引受限" => (Get("FilesChecked"), recheck),
            "已核实未锁定项" => (Get("UnlockedChecked"), Get("OfflineExcluded")),
            _ => (Get("CheckResults"), Get("SeeDetails"))
        };
        if (original.Headline == "清理完成" && !hasLatestScan)
            next = (next.Length > 0 ? next + Environment.NewLine : "") + Get("ListUnavailable");

        string counts = Format("Totals", result.OkCount, result.SkippedCount, result.FailCount);
        string summary = original.IsStopped ? counts : Localize(original.ToastBody);
        string details = next.Length > 0 ? summary + Environment.NewLine + next : summary;
        return new(headline, details, details, Localize(original.Details), original.IsStopped);
    }
}