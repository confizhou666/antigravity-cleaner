using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner.FaultSuite;

internal static class DbFaultTests
{
    public static void RunAll(FaultRunner runner, string root)
    {
        runner.RunCase(root, "B2_01_CorruptSummariesDb_ProtectsAllSessions", B2_01_CorruptSummariesDb);
        runner.RunCase(root, "B2_02_WalVariants_UnmergedTruncatedTamperedZeroJournal", B2_02_WalVariants);
        runner.RunCase(root, "B2_03_SummariesDbLocked_ScanAndApplySafe", B2_03_SummariesDbLocked);
        runner.RunCase(root, "B2_04_SchemaDrift_MissingColumnsAndInvalidTypes", B2_04_SchemaDrift);
        runner.RunCase(root, "B2_05_HubIndex_VariantsAndMarkersOnlyVerify", B2_05_HubIndexVariants);
        runner.RunCase(root, "B2_06_SqliteTriggerRollback_PreservesHubAndLocks", B2_06_SqliteTriggerRollback);
        runner.RunCase(root, "B2_07_SqliteCommitOk_CommitHubFails_ReadOnlyHub", B2_07_SqliteOkCommitHubFails);
        runner.RunCase(root, "B2_08_IndexChangedAfterBackup_AbortsBeforeDelete", B2_08_IndexChangedAfterBackup);
        runner.RunCase(root, "B2_09_ConvDbJournalAndUnexpectedSidecars_Protected", B2_09_ConvJournalProtected);
        runner.RunCase(root, "B2_10_DaemonAndPresence_CorruptLiveAndMissingRootLock", B2_10_DaemonAndPresence);
        runner.RunCase(root, "B2_11_Type22Reference_WalAndMidCommitRef_Vetoes", B2_11_Type22ReferenceFaults);
        runner.RunCase(root, "B2_12_ConcurrentWalWriter_SnapshotIsolation", B2_12_ConcurrentWalWriter);
    }

    private static void B2_01_CorruptSummariesDb(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        string id = FaultHelpers.NewId();
        File.WriteAllText(Path.Combine(engine.ConvDir, id + ".db"), "payload", Encoding.UTF8);
        Directory.CreateDirectory(Path.Combine(engine.BrainDir, id));
        File.WriteAllText(engine.SummariesDbPath, "NOT_A_VALID_SQLITE_DB_HEADER", Encoding.UTF8);

        var scan = engine.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
        FaultRunner.Assert(scan.DbLoadFailed && scan.TargetConvIdsForDb.Count == 0
            && !scan.Actions.Any(a => a.Category is CleanupCategory.DeletedTrees or CleanupCategory.IdleSubagents or CleanupCategory.SqliteVacuum),
            "损坏汇总库应锁定全部会话清理与索引维护");
    }

    private static void B2_02_WalVariants(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, child, owner, 1, "worker", cMeta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta))
        ]);

        // Switch to WAL with uncommitted checkpoint
        byte[] dbSnapshot;
        byte[] validWal;
        string walPath = engine.SummariesDbPath + "-wal";
        using (var writer = FaultHelpers.OpenDb(engine.SummariesDbPath))
        using (var cmd = writer.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE conversations_fts SET archived=1 WHERE conversation_id='{child}';";
            cmd.ExecuteNonQuery();
            using var dbFs = new FileStream(engine.SummariesDbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dbMs = new MemoryStream();
            dbFs.CopyTo(dbMs);
            dbSnapshot = dbMs.ToArray();
            using var walFs = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var walMs = new MemoryStream();
            walFs.CopyTo(walMs);
            validWal = walMs.ToArray();
        }
        File.WriteAllBytes(engine.SummariesDbPath, dbSnapshot);
        File.WriteAllBytes(walPath, validWal);
        FaultRunner.Assert(File.Exists(walPath) && new FileInfo(walPath).Length > 0, "应生成非空 WAL");

        // (a) Valid unmerged WAL read via snapshot without creating -shm on source
        var sWal = engine.Scan(new CleanupOptions { DryRunCli = true, GraceMinutes = 0 });
        FaultRunner.Assert(!sWal.DbLoadFailed && sWal.UsedIndexSnapshot && sWal.TargetConvIdsForDb.Count == 0
            && !File.Exists(engine.SummariesDbPath + "-shm"),
            "未合并 WAL 应通过副本读取到归档保护且不创建原目录 -shm");

        // (b) Truncated WAL
        File.WriteAllBytes(walPath, validWal[..^1]);
        FaultRunner.Assert(engine.Scan(new CleanupOptions { DryRunCli = true }).DbLoadFailed,
            "截断 WAL 必须报错锁定");

        // (c) Same-length bit-flipped WAL
        byte[] tampered = (byte[])validWal.Clone();
        tampered[^1] ^= 0xFF;
        File.WriteAllBytes(walPath, tampered);
        FaultRunner.Assert(engine.Scan(new CleanupOptions { DryRunCli = true }).DbLoadFailed,
            "同长篡改 WAL 必须触发校验失败锁定");

        // (d) Restore WAL -> checkpoint truncate -> 0-byte WAL must succeed
        File.WriteAllBytes(walPath, validWal);
        FaultHelpers.ExecSql(engine.SummariesDbPath, "PRAGMA wal_checkpoint(TRUNCATE);");
        File.WriteAllBytes(walPath, []);
        var zeroWal = engine.Scan(new CleanupOptions { DryRunCli = true, GraceMinutes = 0 });
        FaultRunner.Assert(!zeroWal.DbLoadFailed, "0 字节 WAL 应可正常读取");

        // (e) Stale 0-byte -journal must trigger DbLoadFailed
        string journalPath = engine.SummariesDbPath + "-journal";
        File.WriteAllBytes(journalPath, []);
        FaultRunner.Assert(engine.Scan(new CleanupOptions { DryRunCli = true }).DbLoadFailed,
            "存在 -journal 回滚日志（即使 0 字节）必须触发 DbLoadFailed");
    }

    private static void B2_03_SummariesDbLocked(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string id = FaultHelpers.NewId();
        FaultHelpers.SeedModernSession(engine, id, null, 0, "", FaultHelpers.BuildRootMeta(id), DateTime.UtcNow.AddDays(-10));

        using var held = new FileStream(engine.SummariesDbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var scan = engine.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
        FaultRunner.Assert(scan.DbLoadFailed && scan.TargetConvIdsForDb.Count == 0,
            "汇总库被其他进程独占锁定时 Scan 应设置 DbLoadFailed=true 且不崩溃");
    }

    private static void B2_04_SchemaDrift(string root)
    {
        // (a) Missing expected columns -> DbLoadFailed
        var e1 = FaultHelpers.CreateIsolatedEngine(Path.Combine(root, "missing-col"));
        FaultHelpers.ExecSql(e1.SummariesDbPath, "CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY);");
        string id1 = FaultHelpers.NewId();
        FaultHelpers.ExecSql(e1.SummariesDbPath, $"INSERT INTO conversation_summaries VALUES ('{id1}');");
        FaultRunner.Assert(e1.Scan(new CleanupOptions()).DbLoadFailed,
            "缺少预期关键列时应触发 DbLoadFailed=true");

        // (b) conversations_fts.archived = 2 (unexpected nonzero value) must be preserved
        var e2 = FaultHelpers.CreateIsolatedEngine(Path.Combine(root, "fts-val-2"));
        FaultHelpers.CreateModernSummariesSchema(e2.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(e2, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(e2, child, owner, 1, "worker", cMeta, old);
        FaultHelpers.ExecSql(e2.SummariesDbPath, $"UPDATE conversations_fts SET archived=2 WHERE conversation_id='{child}';");
        File.WriteAllBytes(Path.Combine(e2.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta))
        ]);
        var s2 = e2.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
        FaultRunner.Assert(!s2.TargetConvIdsForDb.Contains(child),
            "conversations_fts.archived 非 0 异常值 (2) 应保守归档保护");
    }

    private static void B2_05_HubIndexVariants(string root)
    {
        // (a)-(c) Corrupt / missing / mismatch Hub
        var e1 = FaultHelpers.CreateIsolatedEngine(Path.Combine(root, "hub-variants"));
        FaultHelpers.CreateModernSummariesSchema(e1.SummariesDbPath);
        string missing = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] cMeta = FaultHelpers.BuildWorkflowMeta(missing, 4);
        FaultHelpers.SeedModernSession(e1, child, null, 0, "worker", cMeta, old);

        string hubPath = Path.Combine(e1.AgyDir, "agyhub_summaries_proto.pb");
        File.WriteAllBytes(hubPath, [10, 0x80]); // truncated varint
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        opts.ConfirmedDeletedRoots.Add(missing);
        FaultRunner.Assert(e1.Scan(opts).DbLoadFailed, "损坏/截断辅助索引应触发 DbLoadFailed=true");

        File.Delete(hubPath);
        var noHub = e1.Scan(opts);
        FaultRunner.Assert(noHub.MissingRoots.Count == 0 && noHub.TargetConvIdsForDb.Count == 0,
            "辅助索引缺失时即使确认删除也不得放行");

        // Mismatch digest between raw_summary and Hub
        File.WriteAllBytes(hubPath, FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(FaultHelpers.BuildWorkflowMeta(missing, 9))));
        FaultRunner.Assert(e1.Scan(opts).TargetConvIdsForDb.Count == 0,
            "辅助索引摘要哈希与主库不一致时应保护");

        // (d) BUG-03: Hub has ONLY Markers remaining after legitimately removing all local summaries
        var e2 = FaultHelpers.CreateIsolatedEngine(Path.Combine(root, "hub-markers-only"));
        FaultHelpers.CreateModernSummariesSchema(e2.SummariesDbPath);
        string remoteId = FaultHelpers.NewId();
        string owner2 = FaultHelpers.NewId();
        string child2 = FaultHelpers.NewId();
        byte[] oMeta2 = FaultHelpers.BuildRootMeta(owner2);
        byte[] cMeta2 = FaultHelpers.BuildChildMeta(owner2, owner2);
        FaultHelpers.SeedModernSession(e2, owner2, null, 0, "", oMeta2, old);
        FaultHelpers.SeedModernSession(e2, child2, owner2, 1, "worker", cMeta2, old);
        // Only child2 + remote marker in Hub? No, owner2 also in Hub, so delete missing-root's sole summary while remote marker stays!
        FaultHelpers.ExecSql(e2.SummariesDbPath, $"DELETE FROM conversation_summaries WHERE conversation_id='{owner2}'; DELETE FROM conversations_fts WHERE conversation_id='{owner2}'; DELETE FROM conversation_parents;");
        File.Delete(Path.Combine(e2.ConvDir, owner2 + ".db"));
        Directory.Delete(Path.Combine(e2.BrainDir, owner2), true);
        // Re-seed child2 as workflow under deleted owner2 so it's the sole summary in Hub + 1 remote marker
        FaultHelpers.ExecSql(e2.SummariesDbPath, $"DELETE FROM conversation_summaries; DELETE FROM conversations_fts;");
        File.Delete(Path.Combine(e2.ConvDir, child2 + ".db"));
        Directory.Delete(Path.Combine(e2.BrainDir, child2), true);
        byte[] wfMeta = FaultHelpers.BuildWorkflowMeta(owner2, 1);
        FaultHelpers.SeedModernSession(e2, child2, null, 0, "worker", wfMeta, old);
        File.WriteAllBytes(Path.Combine(e2.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(child2, FaultHelpers.WrapRawSummary(wfMeta)),
            .. FaultHelpers.BuildHubMarkerEntry(remoteId)
        ]);
        var o2 = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        o2.ConfirmedDeletedRoots.Add(owner2);
        var s2 = e2.Scan(o2);
        FaultRunner.Assert(s2.TargetConvIdsForDb.SetEquals([child2]), "应选中仅存的本地工作流子会话");
        var apply2 = e2.Apply(s2, o2);
        FaultRunner.Assert(apply2.ExitCode == 0 && apply2.Verification is { Passed: true, RemainingIds: 0 },
            $"BUG-03: 辅助索引仅余保留标记(Markers)时合法清空本地 Summaries 后，VerifyCleanup 不得误报失败 (ExitCode={apply2.ExitCode}, Err={apply2.Verification?.Error})");
    }

    private static void B2_06_SqliteTriggerRollback(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, child, owner, 1, "worker", cMeta, old);
        byte[] hubBytes =
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta))
        ];
        string hubPath = Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb");
        File.WriteAllBytes(hubPath, hubBytes);

        FaultHelpers.ExecSql(engine.SummariesDbPath,
            "CREATE TRIGGER abort_fts BEFORE DELETE ON conversations_fts BEGIN SELECT RAISE(ABORT, 'fault'); END;");
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        // Explicitly exercise post-file-phase SQLite rollback + Hub preservation + MarkerPath lock
        var res = engine.Apply(engine.Scan(opts), opts);

        FaultRunner.Assert(res.ExitCode == 1 && res.Verification is { Passed: false, RemainingIds: 1 },
            "触发器回滚后应返回 ExitCode=1 且复扫检出残留 ID");
        FaultRunner.Assert(FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 2,
            "SQLite 三表应整体回滚");
        FaultRunner.Assert(File.ReadAllBytes(hubPath).SequenceEqual(hubBytes),
            "SQLite 失败后 CommitHub 不得修改辅助索引");
        FaultRunner.Assert(File.Exists(engine.MarkerPath),
            "文件已处理而索引回滚必须保留中断锁");
    }

    private static void B2_07_SqliteOkCommitHubFails(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, child, owner, 1, "worker", cMeta, old);
        string hubPath = Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb");
        byte[] hubBytes =
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta))
        ];
        File.WriteAllBytes(hubPath, hubBytes);

        // Distinguish refusal at preflight from a write permission change after file operations.
        File.SetAttributes(hubPath, FileAttributes.ReadOnly);
        try
        {
            var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
            var early = engine.Apply(engine.Scan(opts), opts);
            string childDb = Path.Combine(engine.ConvDir, child + ".db");
            FaultRunner.Assert(early.ExitCode == 2 && early.OkCount == 0 && !File.Exists(engine.MarkerPath)
                && File.Exists(childDb) && File.ReadAllBytes(hubPath).AsSpan().SequenceEqual(hubBytes)
                && FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 2,
                "preflight must protect the files and both indexes");
            File.SetAttributes(hubPath, FileAttributes.Normal);
            bool injected = false;
            var res = engine.Apply(engine.Scan(opts), opts, onProgress: (_, _, label) =>
            {
                if (!injected && label.StartsWith("正在清理 SQLite", StringComparison.Ordinal))
                {
                    File.SetAttributes(hubPath, FileAttributes.ReadOnly);
                    injected = true;
                }
            });
            FaultRunner.Assert(injected && !File.Exists(childDb), "expected the actual file-to-index boundary");
            FaultRunner.Assert(res.ExitCode == 1 && File.Exists(engine.MarkerPath),
                $"CommitHub 失败时必须 ExitCode=1 且保留中断锁 (ExitCode={res.ExitCode})");

            long dbRows = FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries");
            bool hubStillHasChild = HubIndex.Read(hubPath, shared: true).Contains(child);
            if (dbRows == 1 && hubStillHasChild)
            {
                // Split-brain occurred (tx committed, Hub failed): must report partial completion accurately (not just "[SQLite 失败]")
                FaultRunner.Assert(res.Verification is { Passed: false, RemainingIds: 1 },
                    "主库已提交而 Hub 未提交时，复扫必须报告残留 ID");
                FaultRunner.Assert(res.Lines.Any(l => l.Contains("部分完成") || l.Contains("辅助索引")),
                    "BUG-02: tx.Commit() 成功后 CommitHub 失败应准确报告部分完成（当前仅误报 [SQLite 失败]）");
                // Also assert pre-staging would prevent split-brain on ReadOnly HubPath:
                FaultRunner.Assert(dbRows == 2,
                    "BUG-02: 建议在 tx.Commit() 前预检查 Hub 可写性并预生成校验临时文件，避免只读 Hub 造成 SQLite/Hub 裂脑");
            }
            else
            {
                // If fixed via pre-commit staging/writability check, SQLite and Hub BOTH stay consistent (2 rows + Hub intact)!
                FaultRunner.Assert(dbRows == 2 && hubStillHasChild,
                    "预检查阻断时 SQLite 与 Hub 应保持 100% 一致");
            }
        }
        finally
        {
            if (File.Exists(hubPath)) File.SetAttributes(hubPath, FileAttributes.Normal);
        }
    }

    private static void B2_08_IndexChangedAfterBackup(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, child, owner, 1, "worker", cMeta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta))
        ]);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var res = engine.Apply(engine.Scan(opts), opts, onProgress: (_, _, label) =>
        {
            if (label == "汇总库备份完成")
                FaultHelpers.ExecSql(engine.SummariesDbPath, $"UPDATE conversation_summaries SET not_fully_idle=1 WHERE conversation_id='{owner}';");
        });
        FaultRunner.Assert(res.ExitCode == 2 && File.Exists(Path.Combine(engine.ConvDir, child + ".db")),
            $"备份后索引发生变化必须中止全部删除，ExitCode={res.ExitCode}");
    }

    private static void B2_09_ConvJournalProtected(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string c1 = FaultHelpers.NewId();
        string c2 = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] m1 = FaultHelpers.BuildChildMeta(owner, owner);
        byte[] m2 = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, c1, owner, 1, "w1", m1, old);
        FaultHelpers.SeedModernSession(engine, c2, owner, 1, "w2", m2, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(c1, FaultHelpers.WrapRawSummary(m1)),
            .. FaultHelpers.BuildHubSummaryEntry(c2, FaultHelpers.WrapRawSummary(m2))
        ]);

        File.WriteAllBytes(Path.Combine(engine.ConvDir, c1 + ".db-journal"), []);
        File.WriteAllBytes(Path.Combine(engine.ConvDir, c2 + ".db.unexpected"), [1]);

        var scan = engine.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
        FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(c1) && !scan.TargetConvIdsForDb.Contains(c2),
            "含 .db-journal 或未知附属文件的会话必须保护");
    }

    private static void B2_10_DaemonAndPresence(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string missingRoot = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] cMeta = FaultHelpers.BuildWorkflowMeta(missingRoot, 4);
        FaultHelpers.SeedModernSession(engine, child, null, 0, "worker", cMeta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
            FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta)));

        // Daemon edge cases
        string badDaemon = Path.Combine(engine.DaemonDir, "bad.json");
        string liveDaemon = Path.Combine(engine.DaemonDir, "live.json");
        string futureDaemon = Path.Combine(engine.DaemonDir, "future.json");
        File.WriteAllText(badDaemon, "{");
        File.WriteAllText(liveDaemon, $"{{\"pid\": {Environment.ProcessId}}}");
        File.WriteAllText(futureDaemon, "{\"pid\": 999999}");
        File.SetLastWriteTimeUtc(badDaemon, old);
        File.SetLastWriteTimeUtc(liveDaemon, old);
        File.SetLastWriteTimeUtc(futureDaemon, DateTime.UtcNow.AddHours(2));

        // Presence edge cases: non-UUID and missing root's sole remaining .lock
        string nonUuidLock = Path.Combine(engine.PresenceDir, "not-a-uuid.lock");
        string rootLock = Path.Combine(engine.PresenceDir, missingRoot + ".lock");
        File.WriteAllText(nonUuidLock, "");
        File.WriteAllText(rootLock, "");
        File.SetLastWriteTimeUtc(nonUuidLock, old);
        File.SetLastWriteTimeUtc(rootLock, old);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var scan = engine.Scan(opts);
        FaultRunner.Assert(!scan.Actions.Any(a => a.TargetPath == badDaemon || a.TargetPath == liveDaemon || a.TargetPath == futureDaemon),
            "损坏/存活PID/未来时间 daemon 文件应全部保留");
        FaultRunner.Assert(!scan.Actions.Any(a => a.TargetPath == nonUuidLock),
            "非 UUID presence 锁文件应保留");
        FaultRunner.Assert(scan.MissingRoots.Count == 0, "主对话仍有 presence 锁时不应进入 MissingRoots");
        FaultRunner.Assert(!scan.Actions.Any(a => a.TargetPath == rootLock),
            "BUG-05: 仍有存活子会话的缺失主对话仅存 presence/<root>.lock 时，OrphansAndLocks 不得删除该锁导致下次扫描解锁");
    }

    private static void B2_11_Type22ReferenceFaults(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string missing = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        string detached = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] cMeta = FaultHelpers.BuildWorkflowMeta(missing, 4);
        FaultHelpers.SeedModernSession(engine, child, null, 0, "worker", cMeta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta)),
            .. FaultHelpers.BuildHubMarkerEntry(FaultHelpers.NewId())
        ]);

        FaultHelpers.SeedType22Database(engine, detached, missing);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        opts.ConfirmedDeletedRoots.Add(missing);
        FaultRunner.Assert(engine.Scan(opts).MissingRoots.Count == 0 && engine.Scan(opts).TargetConvIdsForDb.Count == 0,
            "类型 22 外部引用应阻止将主对话判为缺失");

        // Unmerged WAL on detached Type 22 DB
        string wal = Path.Combine(engine.ConvDir, detached + ".db-wal");
        File.WriteAllBytes(wal, [1, 2, 3]);
        FaultRunner.Assert(engine.Scan(opts).DbLoadFailed, "类型 22 库存在未合并 WAL 必须暂停会话清理");
        File.Delete(wal);

        // Remove detached DB for preview, then inject it right before SQLite tx
        File.Delete(Path.Combine(engine.ConvDir, detached + ".db"));
        var preview = engine.Scan(opts);
        FaultRunner.Assert(preview.TargetConvIdsForDb.SetEquals([child]), "移除类型 22 后应进入预览");

        var res = engine.Apply(preview, opts, onProgress: (_, _, label) =>
        {
            if (label.StartsWith("正在清理 SQLite", StringComparison.Ordinal))
                FaultHelpers.SeedType22Database(engine, detached, missing);
        });
        FaultRunner.Assert(res.ExitCode == 1 && FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 1,
            "SQLite 事务阶段新出现类型 22 引用必须保留索引并返回 ExitCode=1");
    }

    private static void B2_12_ConcurrentWalWriter(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, child, owner, 1, "worker", cMeta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta))
        ]);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);

        using (var writer = FaultHelpers.OpenDb(engine.SummariesDbPath))
        {
            using (var cmd = writer.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA journal_mode=WAL; BEGIN IMMEDIATE; UPDATE conversation_summaries SET not_fully_idle=1 WHERE conversation_id='{owner}';";
                cmd.ExecuteNonQuery();
            }
            var during = Task.Run(() => engine.Scan(new CleanupOptions { DryRunCli = true, GraceMinutes = 0 })).GetAwaiter().GetResult();
            FaultRunner.Assert(!during.DbLoadFailed && during.TargetConvIdsForDb.SetEquals([child]),
                "并发未提交事务时只读快照应看到已提交一致视图");

            using (var commitCmd = writer.CreateCommand())
            {
                commitCmd.CommandText = "COMMIT;";
                commitCmd.ExecuteNonQuery();
            }
        }

        var aborted = engine.Apply(preview, opts);
        FaultRunner.Assert(aborted.ExitCode == 2 && File.Exists(Path.Combine(engine.ConvDir, child + ".db")),
            "并发写入提交主对话活跃状态后 Apply 必须整批中止");
    }
}
