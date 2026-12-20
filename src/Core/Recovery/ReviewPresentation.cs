namespace AntigravityCleaner.Recovery;

// Presentation only: execution counters describe work reported, not an independent verification.
internal readonly record struct ReviewPresentation(string Headline, string Details, string ToastBody, bool IsStopped)
{
    internal static ReviewPresentation From(ApplyResult result, bool hasLatestScan, bool unlockedOnly)
    {
        string counts = $"已处理 {result.OkCount} 项 · 跳过 {result.SkippedCount} 项 · 失败 {result.FailCount} 项";
        if (result.ExitCode is 2 or 3)
        {
            string stopHeadline = result.FailCount > 0 ? "清理失败，已中止" : "清理已中止";
            string stopDetails = counts + Environment.NewLine + "请核对最新清单和日志。";
            return new(stopHeadline, stopDetails, stopDetails, true);
        }

        var check = result.Verification;
        string amounts = result.RecycledBytes > 0
            ? $"已移入回收站 {Formatters.FormatSize(result.RecycledBytes)}（仍占空间）"
            : "";
        if (result.FreedBytes > 0 || amounts.Length == 0)
            amounts += (amounts.Length == 0 ? "" : " · ") + $"预计释放 {Formatters.FormatSize(result.FreedBytes)}";

        string details = counts + Environment.NewLine + amounts + Environment.NewLine
            + (check?.Summary ?? "未完成复扫");

        // The engine's completion verdict is about the approved targets, not
        // every conversation or whether a second UI refresh succeeded.
        if (result.Completion is CleanupCompletion.Complete or CleanupCompletion.CompleteWithUnrelatedLimitations)
            return new("清理完成", details,
                $"已处理 {result.OkCount} 项" + Environment.NewLine + amounts, false);

        if (result.Completion == CleanupCompletion.Partial)
            return new("清理部分完成", details, counts + Environment.NewLine + amounts, false);

        string headline = result.FailCount > 0 ? (result.OkCount > 0 ? "部分项目清理失败" : "清理失败")
            : check == null || check.Error != null || check.UnknownPaths > 0 || !hasLatestScan ? "复扫未能全部核实"
            : check.RemainingPaths > 0 ? "复扫发现原目标仍存在"
            : check.RemainingIds is > 0 ? "复扫发现索引仍有残留"
            : !check.Passed || result.ExitCode != 0 ? "复扫未能全部核实"
            : result.SkippedCount > 0 || check.DeferredItems > 0 ? "部分执行，仍有跳过或延后项"
            : check.PendingItems is > 0 ? (check.IndexExcluded ? "复扫仍有待清项，索引受限" : "原目标已核实，仍有待清项")
            : check.IndexExcluded ? "已核实文件，索引受限"
            : unlockedOnly ? "已核实未锁定项" : "复扫未能全部核实";
        return new(headline, details, counts + Environment.NewLine + amounts, false);
    }
}