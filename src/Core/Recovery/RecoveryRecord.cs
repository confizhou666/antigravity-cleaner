namespace AntigravityCleaner.Recovery;

// Count-only summary of observations supplied by the caller. No file or backup is opened here,
// and the status does not authorize a cleanup or restore.
internal readonly record struct RecoveryRecord
{
    private RecoveryRecord(int plannedItems, bool backupAttempted, int? verifiedBackupItems,
        bool restoreAttempted, int? verifiedRestoreItems)
    {
        PlannedItems = plannedItems;
        BackupVerificationAttempted = backupAttempted;
        VerifiedBackupItems = verifiedBackupItems;
        RestoreVerificationAttempted = restoreAttempted;
        VerifiedRestoreItems = verifiedRestoreItems;
    }

    public int PlannedItems { get; }
    public bool BackupVerificationAttempted { get; }
    public int? VerifiedBackupItems { get; }
    public bool RestoreVerificationAttempted { get; }
    public int? VerifiedRestoreItems { get; }

    public RecoveryStatus Status => PlannedItems == 0 ? RecoveryStatus.Unknown
        : RestoreVerificationAttempted ? VerificationStatus(VerifiedRestoreItems, RecoveryStatus.Restored)
        : BackupVerificationAttempted ? VerificationStatus(VerifiedBackupItems, RecoveryStatus.Available)
        : RecoveryStatus.Prepared;

    public static RecoveryRecord Prepare(int plannedItems)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(plannedItems);
        return new(plannedItems, false, null, false, null);
    }

    // null records an attempted check without a reliable count, not an observed zero.
    public RecoveryRecord RecordBackupVerification(int? confirmedItems)
    {
        if (PlannedItems == 0 || RestoreVerificationAttempted)
            throw new InvalidOperationException("Backup verification requires a prepared record before restore verification.");

        ValidateCount(confirmedItems);
        return new(PlannedItems, true, confirmedItems, false, null);
    }

    public RecoveryRecord RecordRestoreVerification(int? confirmedItems)
    {
        if (PlannedItems == 0 || !BackupVerificationAttempted || VerifiedBackupItems != PlannedItems)
            throw new InvalidOperationException("Restore verification requires a previously verified backup.");

        ValidateCount(confirmedItems);
        return new(PlannedItems, true, VerifiedBackupItems, true, confirmedItems);
    }

    private void ValidateCount(int? confirmedItems)
    {
        if (confirmedItems is int count && (count < 0 || count > PlannedItems))
            throw new ArgumentOutOfRangeException(nameof(confirmedItems));
    }

    private RecoveryStatus VerificationStatus(int? count, RecoveryStatus complete) =>
        count == PlannedItems ? complete : count is > 0 ? RecoveryStatus.Partial : RecoveryStatus.Unknown;
}
