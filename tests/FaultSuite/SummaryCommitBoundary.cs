namespace AntigravityCleaner;

public sealed partial class CleanerEngine
{
    internal Action? TestAfterSummaryCommit { get; set; }
    partial void OnSummaryCommitted() => TestAfterSummaryCommit?.Invoke();
}
