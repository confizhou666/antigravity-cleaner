using System.IO;
using System.Text;
using System.Text.Json;
using static AntigravityCleaner.FaultSuite.FaultHelpers;

namespace AntigravityCleaner.FaultSuite;

internal static class Rc3SafetyTests
{
    private const string First = "11111111-1111-4111-8111-111111111111";
    private const string Second = "21111111-1111-4111-8111-111111111111";

    public static void RunAll(FaultRunner runner, string root)
    {
        runner.RunCase(root, "CLI_Index_Backups_And_Commands", CliCommands);
        runner.RunCase(root, "CLI_Logs_Fences_And_Offline", CliLogs);
        runner.RunCase(root, "CLI_Brain_Multiple_And_Recent", CliBrain);
        runner.RunCase(root, "CLI_Brain_ActivityBounds", CliBrainActivityBounds);
        runner.RunCase(root, "CLI_Brain_References_And_LateChanges", CliBrainReferences);
        runner.RunCase(root, "Desktop_PeerIds_And_UnrelatedWal", r => PeerIds(r, ClientProfile.Desktop));
        runner.RunCase(root, "CLI_PeerIds_And_UnrelatedWal", r => PeerIds(r, ClientProfile.AgyCli));
        runner.RunCase(root, "MissingRoot_ManualExpiryAndSnapshot", r => CheckMissingExpiry(r, false));
        runner.RunCase(root, "MissingRoot_ScheduledExpiry", r => CheckMissingExpiry(r, true));
        runner.RunCase(root, "MissingRoot_SiblingVeto", CheckMissingSiblingVeto);
        runner.RunCase(root, "RC5_CacheOnly_UnrelatedWalDoesNotLock", CheckCacheOnlyWal);
        runner.RunCase(root, "RC5_CacheOnly_RecreatedPathKeepsMarker", r => CheckCacheOnlyMarker(r, false));
        runner.RunCase(root, "RC5_CacheOnly_ReplacedMarkerSurvives", r => CheckCacheOnlyMarker(r, true));
        runner.RunCase(root, "RC5_MissingMarkerCannotReportSuccess", CheckMissingMarker);
        // Group A: Current membership and index checks are independent of observation history.
        runner.RunCase(root, "RC3_A_IndependentSecondEngineObservation_Permanent", r => A_IndependentSecondEngineObservation(r, useRecycle: false));
        runner.RunCase(root, "RC3_A_IndependentSecondEngineObservation_SimRecycle", r => A_IndependentSecondEngineObservation(r, useRecycle: true));
        runner.RunCase(root, "RC3_A_CorruptedAndTruncatedHistory_Permanent", r => A_CorruptedAndTruncatedHistory(r, useRecycle: false));
        runner.RunCase(root, "RC3_A_CorruptedAndTruncatedHistory_SimRecycle", r => A_CorruptedAndTruncatedHistory(r, useRecycle: true));
        runner.RunCase(root, "RC3_A_PositiveControl_ValidConfirmation_Permanent", r => A_PositiveControl_ValidConfirmation(r, useRecycle: false));
        runner.RunCase(root, "RC3_A_PositiveControl_ValidConfirmation_SimRecycle", r => A_PositiveControl_ValidConfirmation(r, useRecycle: true));

        // Group B: Pre-group whole-conversation verification
        runner.RunCase(root, "RC3_B_RefBetween_IndexedType4_Permanent", r => B_RefBetween(r, useRecycle: false, detachedType22: false));
        runner.RunCase(root, "RC3_B_RefBetween_IndexedType4_SimRecycle", r => B_RefBetween(r, useRecycle: true, detachedType22: false));
        runner.RunCase(root, "RC3_B_RefBetween_DetachedType22_Permanent", r => B_RefBetween(r, useRecycle: false, detachedType22: true));
        runner.RunCase(root, "RC3_B_RefBetween_DetachedType22_SimRecycle", r => B_RefBetween(r, useRecycle: true, detachedType22: true));
        runner.RunCase(root, "RC3_B_NewDependent_DirectChild_Permanent", r => B_NewDependent(r, useRecycle: false, workflow: false));
        runner.RunCase(root, "RC3_B_NewDependent_DirectChild_SimRecycle", r => B_NewDependent(r, useRecycle: true, workflow: false));
        runner.RunCase(root, "RC3_B_NewDependent_WorkflowChild_Permanent", r => B_NewDependent(r, useRecycle: false, workflow: true));
        runner.RunCase(root, "RC3_B_NewDependent_WorkflowChild_SimRecycle", r => B_NewDependent(r, useRecycle: true, workflow: true));
        runner.RunCase(root, "RC3_B_HubReturn_MissingRoot_Permanent", r => B_HubReturn(r, useRecycle: false));
        runner.RunCase(root, "RC3_B_HubReturn_MissingRoot_SimRecycle", r => B_HubReturn(r, useRecycle: true));
        runner.RunCase(root, "RC3_B_WorkBetween_ExistingBrain_Permanent", r => B_WorkBetween(r, useRecycle: false, brandNewBrain: false));
        runner.RunCase(root, "RC3_B_WorkBetween_ExistingBrain_SimRecycle", r => B_WorkBetween(r, useRecycle: true, brandNewBrain: false));
        runner.RunCase(root, "RC3_B_WorkBetween_BrandNewBrain_Permanent", r => B_WorkBetween(r, useRecycle: false, brandNewBrain: true));
        runner.RunCase(root, "RC3_B_WorkBetween_BrandNewBrain_SimRecycle", r => B_WorkBetween(r, useRecycle: true, brandNewBrain: true));
        runner.RunCase(root, "RC3_B_IntraGroupConflict_BrainDeliverableAfterDbDeleted_Permanent", B_IntraGroupConflict_BrainDeliverableAfterDbDeleted);

        // Group C: Pre-file-phase index rejection
        runner.RunCase(root, "RC3_C_PreExistingUnexpectedForeignKey_RejectsBeforeFirstFile_Permanent", r => C_PreExistingUnexpectedForeignKey(r, useRecycle: false));
        runner.RunCase(root, "RC3_C_PreExistingUnexpectedForeignKey_RejectsBeforeFirstFile_SimRecycle", r => C_PreExistingUnexpectedForeignKey(r, useRecycle: true));

        // Group D: Unmerged writes
        runner.RunCase(root, "RC3_D_NonEmptyWalEntersMidBatch_Permanent", r => D_NonEmptyWalEntersMidBatch(r, useRecycle: false));
        runner.RunCase(root, "RC3_D_NonEmptyWalEntersMidBatch_SimRecycle", r => D_NonEmptyWalEntersMidBatch(r, useRecycle: true));

        // P1: Scheduler retry on HasUnverifiedIndexedRefs
        runner.RunCase(root, "RC3_P1_UnverifiedRefsZeroTargets_RetriesNextDay_Permanent", r => P1_UnverifiedRefsZeroTargets_RetriesNextDay(r, useRecycle: false));
        runner.RunCase(root, "RC3_P1_UnverifiedRefsZeroTargets_RetriesNextDay_SimRecycle", r => P1_UnverifiedRefsZeroTargets_RetriesNextDay(r, useRecycle: true));
        runner.RunCase(root, "RC3_P1_PartialCacheSuccessWithUnverifiedRefs_StillRetries_Permanent", r => P1_PartialCacheSuccessWithUnverifiedRefs(r, useRecycle: false));
        runner.RunCase(root, "RC3_P1_PartialCacheSuccessWithUnverifiedRefs_StillRetries_SimRecycle", r => P1_PartialCacheSuccessWithUnverifiedRefs(r, useRecycle: true));
        runner.RunCase(root, "RC3_P1_PriorLastFullCleanPreservedAcrossBlockedDays_Permanent", r => P1_PriorLastFullCleanPreservedAcrossBlockedDays(r, useRecycle: false));
        runner.RunCase(root, "RC3_P1_PriorLastFullCleanPreservedAcrossBlockedDays_SimRecycle", r => P1_PriorLastFullCleanPreservedAcrossBlockedDays(r, useRecycle: true));
        runner.RunCase(root, "RC3_P1_InterruptedLockWithUnverifiedRefs_BlocksWithRc2_Permanent", r => P1_InterruptedLockWithUnverifiedRefs(r, useRecycle: false));
        runner.RunCase(root, "RC3_P1_InterruptedLockWithUnverifiedRefs_BlocksWithRc2_SimRecycle", r => P1_InterruptedLockWithUnverifiedRefs(r, useRecycle: true));
        runner.RunCase(root, "RC3_P1_NormalCleanAdvancesTimestampAndSkipsWithinInterval_Permanent", r => P1_NormalCleanAdvancesTimestampAndSkips(r, useRecycle: false));
        runner.RunCase(root, "RC3_P1_NormalCleanAdvancesTimestampAndSkipsWithinInterval_SimRecycle", r => P1_NormalCleanAdvancesTimestampAndSkips(r, useRecycle: true));
    }

    private static string Put(string path, int days = 12, string text = "keep")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-days));
        return path;
    }

    private static void CliCommands(string root)
    {
        var (cli, owner, other, old, hub, _) = SetupTwoIdleChildren(root, true, profile: ClientProfile.AgyCli);
        var desktop = CreateIsolatedEngine(root);
        string gone = NewId(), worker = NewId();
        byte[] meta = BuildWorkflowMeta(gone, 3);
        SeedModernSession(cli, worker, null, 0, "worker", meta, old);
        hub.Add((worker, meta, false));
        WriteHub(cli, hub);
        string precompact = Put(Path.Combine(cli.AgyDir, "conversations_precompact", First + ".db"));
        string backup = Path.Combine(cli.SelfDir, "backups");
        for (int i = 1; i <= 4; i++)
        {
            Put(Path.Combine(backup, $"conversation_summaries_2025010{i}_000000.db"));
            Put(Path.Combine(backup, $"cli_conversation_summaries_2025010{i}_000000.db"));
        }
        FaultRunner.Assert(cli.HubPath == Path.Combine(cli.GeminiDir, "antigravity-cli", "jetbox_summaries_proto.pb")
            && desktop.HubPath == Path.Combine(desktop.GeminiDir, "antigravity", "agyhub_summaries_proto.pb")
            && desktop.AgyDir == cli.PeerDataDir && cli.AgyDir == desktop.PeerDataDir
            && desktop.MarkerPath != cli.MarkerPath, "Profile paths must be distinct");
        string Run(CleanerEngine engine, int expected, params string[] args)
        {
            var output = Console.Out;
            var errors = Console.Error;
            using var buffer = new StringWriter();
            Console.SetOut(buffer);
            Console.SetError(buffer);
            int rc;
            try { rc = App.RunCli(args, engine); }
            finally { Console.SetOut(output); Console.SetError(errors); }
            FaultRunner.Assert(rc == expected, $"CLI rc={rc}, expected {expected}: {buffer}");
            Console.WriteLine($"[CLI] {string.Join(" ", args)} exit={rc}");
            return buffer.ToString();
        }
        Run(desktop, 64, "--profile", "bad", "--dry-run");
        using var preview = JsonDocument.Parse(Run(desktop, 0, "--profile", "cli", "--dry-run", "--json"));
        var actions = preview.RootElement.GetProperty("actions").EnumerateArray().ToArray();
        FaultRunner.Assert(preview.RootElement.GetProperty("profile").GetString() == "cli"
            && actions.Any(a => a.GetProperty("category").GetString() == "IdleSubagents")
            && actions.Any(a => a.GetProperty("category").GetString() == "DeletedTrees")
            && File.Exists(DbPath(cli, First)), "Preview must include idle and missing-root CLI sessions");
        Run(cli, 0, "--profile", "cli", "--apply", "--yes");
        Run(desktop, 0, "--profile", "cli", "--verify-id", First, "--verify-id", Second, "--verify-id", worker);
        var remaining = HubIndex.Read(cli.HubPath);
        FaultRunner.Assert(remaining.Summaries.Count == 2 && remaining.Contains(owner) && remaining.Contains(other)
            && new[] { First, Second, worker }.All(id => CountSummaryRow(cli, id) == 0 && !File.Exists(DbPath(cli, id)))
            && File.Exists(precompact) && !File.Exists(cli.MarkerPath) && !File.Exists(Path.Combine(cli.SelfDir, "state.json")),
            "SQLite, Jetbox and target paths should agree after cleanup");
        FaultRunner.Assert(Directory.GetFiles(backup, "conversation_summaries_*.db").Length == 4
            && Directory.GetFiles(backup, "cli_conversation_summaries_*.db").Length == 3
            && HubIndex.Read(Directory.GetFiles(backup, "cli_*.hub.pb").Single()).Contains(worker)
            && Directory.GetFiles(Path.Combine(root, "sim_recycle_bin"), "*.db").Length == 3, "Separate backup rotation and default recycling");
        const string marker = """{"Started":"2025-01-01T00:00:00Z","Paths":[],"Ids":[],"Backup":null}""";
        Put(cli.MarkerPath, text: marker);
        Put(desktop.MarkerPath, text: marker);
        FaultRunner.Assert(Run(desktop, 0, "--profile", "cli", "--inspect-interrupted").Contains("上次清理中断")
            && File.Exists(cli.MarkerPath), "Inspect is read-only");
        Run(desktop, 0, "--profile", "cli", "--ack-interrupted");
        FaultRunner.Assert(File.Exists(desktop.MarkerPath) && !File.Exists(cli.MarkerPath), "Only CLI marker acknowledged");
    }

    private static void CliLogs(string root)
    {
        var cli = CreateIsolatedEngine(root, ClientProfile.AgyCli);
        var log = Path.Combine(cli.AgyDir, "log");
        string expired = Put(Path.Combine(log, "cli-old.log"), 8);
        string recent = Put(Path.Combine(log, "cli-recent.log"), 2);
        string other = Put(Path.Combine(log, "custom.log"));
        string crash = Put(Path.Combine(cli.CrashesDir, "old.dmp"));
        string tmp = Put(Path.Combine(cli.GeminiDir, $"projects.json.{NewId()}.tmp"));
        string[] keep = [tmp, Put(Path.Combine(cli.AppDataAgy, "Cache", "index")), Put(Path.Combine(cli.AppDataGemini, "old.dat")),
            Put(Path.Combine(cli.LocalUpdater, "old.tmp")), Put(Path.Combine(cli.GlobalScratchDir, "draft")),
            Put(Path.Combine(cli.DaemonDir, "123456.lock")), Put(Path.Combine(cli.PeerDataDir, "brain", NewId(), "note")),
            Put(Path.Combine(cli.AgyDir, "conversations_precompact", NewId() + ".db"))];
        foreach (var path in keep)
        {
            try { cli.Deleter.ValidateTarget(path); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException($"Unexpected CLI fence permission: {path}");
        }
        var opts = new CleanupOptions { UseRecycleBin = false, IncludeLegacy = true, CleanGlobalScratch = true };
        Put(cli.SummariesDbPath, text: "broken");
        var scan = cli.Scan(opts);
        FaultRunner.Assert(scan.Actions.Select(a => a.TargetPath).ToHashSet().SetEquals([expired, crash]), "Only expired CLI logs and crashes selected");
        opts.IdleDays = 14;
        FaultRunner.Assert(!cli.ReevaluateFromSnapshot(opts)!.Actions.Any(a => a.TargetPath == expired), "Log threshold is adjustable");
        opts.IdleDays = 7;
        FaultRunner.Assert(Perf.FastProcess.MatchesClient("agy", cli.Profile) && Perf.FastProcess.MatchesClient("Antigravity-CLI", cli.Profile)
            && !Perf.FastProcess.MatchesClient("Antigravity", cli.Profile) && !Perf.FastProcess.MatchesClient("agy", ClientProfile.Desktop),
            "Client process names are profile-specific");
        using (File.Open(Put(Path.Combine(cli.AgyDir, "lockfile")), FileMode.Open, FileAccess.Read, FileShare.None))
            FaultRunner.Assert(cli.Apply(scan, opts).ExitCode == 2 && File.Exists(expired), "CLI lockfile blocks cleanup");
        var result = cli.Apply(scan, opts);
        FaultRunner.Assert(result.ExitCode == 0 && !File.Exists(expired) && !File.Exists(crash)
            && File.Exists(recent) && File.Exists(other) && keep.All(File.Exists) && !File.Exists(cli.MarkerPath),
            $"Log-only cleanup cannot be locked by an unrelated index: {string.Join(" ", result.Lines)}");
    }

    private static string ShellDirectory(CleanerEngine e, string id, int days = 10, string child = ".system_generated")
    {
        string path = BrainPath(e, id);
        string sub = Path.Combine(path, child);
        Put(Path.Combine(sub, "file.txt"), days);
        Directory.SetLastWriteTimeUtc(sub, DateTime.UtcNow.AddDays(-days));
        Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-days));
        return path;
    }

    private static void CliBrain(string root)
    {
        var cli = CreateIsolatedEngine(root, ClientProfile.AgyCli);
        AttachSimulatedRecycleBin(cli, root);
        CreateModernSummariesSchema(cli.SummariesDbPath);
        foreach (string dir in new[] { cli.WorktreesDir, cli.AnnotDir, cli.PresenceDir, cli.ChapterTitlesDir, cli.BrowserRecDir })
        {
            string id = NewId();
            ShellDirectory(cli, id);
            if (dir == cli.WorktreesDir || dir == cli.BrowserRecDir) Directory.CreateDirectory(Path.Combine(dir, id));
            else Put(Path.Combine(dir, id + (dir == cli.AnnotDir ? ".pbtxt" : dir == cli.PresenceDir ? ".lock" : ".pb")));
        }
        var expired = Enumerable.Range(0, 4).Select(_ => ShellDirectory(cli, NewId())).ToArray();
        foreach (string empty in new[] { ".user_uploaded", "scratch" })
        {
            string dir = Directory.CreateDirectory(Path.Combine(expired[0], empty)).FullName;
            Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddDays(-10));
        }
        Directory.SetLastWriteTimeUtc(expired[0], DateTime.UtcNow.AddDays(-10));
        string recent = NewId();
        ShellDirectory(cli, recent, 2);
        string[] keep = [ShellDirectory(cli, NewId(), child: ".user_uploaded"), ShellDirectory(cli, NewId(), child: "scratch"),
            ShellDirectory(cli, NewId(), child: "unknown"), Put(Path.Combine(cli.BrainDir, NewId(), "draft.txt"))];
        var opts = new CleanupOptions();
        var preview = cli.Scan(opts);
        FaultRunner.Assert(preview.Actions.Count == 4 && preview.TargetConvIdsForDb.Count == 0
            && preview.Actions.All(a => a.Category == CleanupCategory.DeletedTrees && a.RequiresOffline && expired.Contains(a.TargetPath)),
            "Only four expired system-only directories should be eligible");
        var result = cli.Apply(preview, opts);
        FaultRunner.Assert(result.ExitCode == 0 && result.Verification is { Passed: true } && expired.All(path => !Directory.Exists(path))
            && Directory.GetDirectories(Path.Combine(root, "sim_recycle_bin")).Length == 4 && keep.All(Path.Exists)
            && Directory.Exists(BrainPath(cli, recent)) && result.BackupPath == null, $"Folder-only recycle: {string.Join(" ", result.Lines)}");
        opts.ConfirmedDeletedRoots.Add(recent);
        var early = cli.Scan(opts);
        FaultRunner.Assert(early.Actions.Single().ConvId == recent && cli.Apply(early, opts).ExitCode == 0
            && !Directory.Exists(BrainPath(cli, recent)), "Explicit confirmation only for the recent UUID");
    }

    private static void CliBrainReferences(string root)
    {
        var (cli, _, other, _, _, opts) = SetupTwoIdleChildren(root, false, profile: ClientProfile.AgyCli);
        string target = NewId(), referenced = NewId(), kept = NewId(), peer = NewId();
        foreach (string id in new[] { target, referenced, kept, peer }) ShellDirectory(cli, id);
        InsertIndexedRef(cli, other, referenced);
        cli.AddToKeepList(kept);
        Put(Path.Combine(cli.PeerDataDir, "conversations", peer + ".db"));
        opts.IncludeSubagents = false;
        var preview = cli.Scan(opts);
        FaultRunner.Assert(preview.Actions.Single().ConvId == target, "References, peer and keep list protect individual folders");
        Put(Path.Combine(BrainPath(cli, target), ".user_uploaded", "late.txt"));
        FaultRunner.Assert(cli.Apply(preview, opts).ExitCode == 2 && Directory.Exists(BrainPath(cli, target)), "A new upload cancels the preview");
    }

    private static void CliBrainActivityBounds(string root)
    {
        var cli = CreateIsolatedEngine(root, ClientProfile.AgyCli);
        CreateModernSummariesSchema(cli.SummariesDbPath);
        var opts = new CleanupOptions { GraceMinutes = 15 };
        string Add(DateTime stamp)
        {
            string id = NewId();
            Directory.SetLastWriteTimeUtc(Directory.CreateDirectory(BrainPath(cli, id)).FullName, stamp);
            opts.ConfirmedDeletedRoots.Add(id);
            return id;
        }
        var cutoff = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string early = Add(cutoff.AddDays(-1)), boundary = Add(cutoff), future = Add(DateTime.UtcNow.AddDays(1));
        string recent = Add(DateTime.UtcNow.AddMinutes(-5)), outsideGrace = Add(DateTime.UtcNow.AddMinutes(-20));
        cli.TestRunningProcesses = () => ["agy"];
        var online = cli.Scan(opts);
        var badges = online.ProtectedActiveUsers.ToDictionary(x => x.FullId, x => x.Badge);
        FaultRunner.Assert(online.Actions.Count == 1 && online.Actions[0].ConvId == outsideGrace && badges[recent] == "近期活动"
            && new[] { early, boundary, future }.All(id => badges[id] == "活动时间不明"),
            "Invalid times and activity inside the running client's grace period must override confirmation");
        cli.TestRunningProcesses = () => [];
        FaultRunner.Assert(cli.Scan(opts).Actions.Select(a => a.ConvId).ToHashSet().SetEquals([recent, outsideGrace]),
            "Offline confirmation may bypass the grace period but not invalid timestamps");
    }

    private static void PeerIds(string root, ClientProfile profile)
    {
        var (e, owner, _, old, hub, opts) = SetupTwoIdleChildren(root, false, profile: profile);
        var initial = e.Scan(opts);
        FaultRunner.Assert(initial.TargetConvIdsForDb.SetEquals([First, Second]), "An absent peer must not block cleanup");
        var peer = CreateIsolatedEngine(root, profile == ClientProfile.Desktop ? ClientProfile.AgyCli : ClientProfile.Desktop);
        string brain = NewId(), row = NewId(), cached = NewId();
        foreach (string id in new[] { brain, row, cached })
        {
            byte[] meta = BuildChildMeta(owner, owner);
            SeedModernSession(e, id, owner, 1, "w", meta, old);
            hub.Add((id, meta, false));
        }
        WriteHub(e, hub);
        Put(DbPath(peer, First));
        Put(DbPath(peer, NewId()) + "-wal");
        Put(Path.Combine(peer.ConvDir, "unknown.dat"));
        ShellDirectory(peer, brain);
        Directory.CreateDirectory(BrainPath(peer, Second));
        Put(Path.Combine(peer.AgyDir, "cache", "last_conversations.json"), text: JsonSerializer.Serialize(new[] { cached }));
        CreateModernSummariesSchema(peer.SummariesDbPath);
        ExecSql(peer.SummariesDbPath, $"INSERT INTO conversation_summaries(conversation_id,raw_summary) VALUES ('{row}',X'01'), ('{Second}',NULL)");
        using (var writer = OpenDb(peer.SummariesDbPath))
        using (var cmd = writer.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE conversation_summaries SET raw_summary=X'02' WHERE conversation_id='{Second}'";
            cmd.ExecuteNonQuery();
            FaultRunner.Assert(e.Scan(opts).TargetConvIdsForDb.Count == 0, "Read an active ID committed only to the peer WAL");
            cmd.CommandText = $"UPDATE conversation_summaries SET raw_summary=NULL WHERE conversation_id='{Second}'";
            cmd.ExecuteNonQuery();
        }
        using (File.Open(peer.SummariesDbPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var busy = e.Scan(opts);
            FaultRunner.Assert(busy.PeerReadLimited && busy.TargetConvIdsForDb.Contains(Second)
                && !busy.TargetConvIdsForDb.Overlaps([First, cached, brain]), "A busy peer index must not discard other sources or freeze unrelated entries");
        }
        FaultRunner.Assert(e.Scan(opts).TargetConvIdsForDb.SetEquals([Second]),
            "Without app_data_dir, real summaries protect their IDs and NULL placeholders do not");
        string selfDir = Path.GetFileName(e.AgyDir), peerDir = Path.GetFileName(peer.AgyDir);
        ExecSql(peer.SummariesDbPath, $"""
            ALTER TABLE conversation_summaries ADD COLUMN app_data_dir TEXT;
            UPDATE conversation_summaries SET raw_summary=X'02', app_data_dir='{selfDir.ToUpperInvariant()}' WHERE conversation_id='{Second}';
            INSERT INTO conversation_summaries(conversation_id,raw_summary,app_data_dir)
            VALUES ('{First}',X'03','{selfDir}'), ('{brain}',X'04','{selfDir}');
            """);
        foreach (object tag in new object[] { DBNull.Value, "", peerDir })
        {
            ExecSql(peer.SummariesDbPath, $"UPDATE conversation_summaries SET app_data_dir=$tag WHERE conversation_id='{row}'", ("$tag", tag));
            FaultRunner.Assert(!e.Scan(opts).TargetConvIdsForDb.Contains(row), $"Peer-owned or untagged summary must protect the ID ({tag})");
        }
        // Mirror tags do not cancel evidence from physical peer files or folders.
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([Second])
            && scan.KeptReusedSubagents.Count(x => x.Badge == "另一端仍在使用") == 4, "Active peer IDs veto only matching sessions");
        FaultRunner.Assert(e.Apply(scan, opts).ExitCode == 0 && File.Exists(DbPath(e, First)) && !File.Exists(DbPath(e, Second))
            && File.Exists(DbPath(peer, First)) && !File.Exists(peer.SummariesDbPath + "-shm"), "Unrelated peer WAL and unknown file cannot freeze cleanup");
    }

    private static void AttachSimulatedRecycleBin(CleanerEngine engine, string root)
    {
        string simBin = Path.Combine(root, "sim_recycle_bin");
        Directory.CreateDirectory(simBin);
        int seq = 0;
        engine.Deleter.TestRecycleInvoker = paths =>
        {
            foreach (string p in paths)
            {
                string dest = Path.Combine(simBin, $"{Interlocked.Increment(ref seq)}_{Path.GetFileName(p)}");
                if (Directory.Exists(p))
                    Directory.Move(p, dest);
                else if (File.Exists(p))
                    File.Move(p, dest);
            }
            return (0, false);
        };
    }

    private static string DbPath(CleanerEngine e, string cid) => Path.Combine(e.ConvDir, cid + ".db");
    private static string BrainPath(CleanerEngine e, string cid) => Path.Combine(e.BrainDir, cid);

    private static long CountSummaryRow(CleanerEngine e, string cid) =>
        ExecSql(e.SummariesDbPath, "SELECT COUNT(*) FROM conversation_summaries WHERE conversation_id = $c;", ("$c", cid));

    private static void WriteHub(CleanerEngine e, IEnumerable<(string Id, byte[] InnerMeta, bool Archived)> entries)
    {
        var bytes = new List<byte>();
        foreach (var (id, meta, arch) in entries)
            bytes.AddRange(BuildHubSummaryEntry(id, WrapRawSummary(meta, arch)));
        File.WriteAllBytes(e.HubPath, bytes.ToArray());
    }

    private static void InsertIndexedRef(CleanerEngine e, string sourceId, string targetId)
    {
        ExecSql(DbPath(e, sourceId), "INSERT INTO parent_references VALUES (0, $d);", ("$d", BuildType22Ref(targetId)));
    }

    private static void VanishRoot(CleanerEngine e, string ownerId, List<(string Id, byte[] InnerMeta, bool Archived)> hubEntries)
    {
        string db = DbPath(e, ownerId);
        if (File.Exists(db)) File.Delete(db);
        ExecSql(e.SummariesDbPath,
            "DELETE FROM conversation_summaries WHERE conversation_id = $c; DELETE FROM conversations_fts WHERE conversation_id = $c;",
            ("$c", ownerId));
        hubEntries.RemoveAll(x => string.Equals(x.Id, ownerId, StringComparison.OrdinalIgnoreCase));
        WriteHub(e, hubEntries);
    }

    private static CleanerEngine CloneObserverEngine(CleanerEngine original, Func<long>? historyTime = null) =>
        new(original.SelfDir, original.GeminiDir, original.AppDataAgy, original.AppDataGemini, original.LocalUpdater)
        {
            TestRunningProcesses = () => [],
            TestHistoryTime = historyTime
        };

    private static (CleanerEngine Engine, string Owner, string Other, DateTime Old,
        List<(string Id, byte[] InnerMeta, bool Archived)> Hub, CleanupOptions Opts, ScanResult Approved, string HistoryPath)
        SetupWitnessedMissingRoot(string root, bool useRecycle, ref long now, Func<long> clock)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        e.TestHistoryTime = clock;
        CreateModernSummariesSchema(e.SummariesDbPath);

        DateTime old = DateTime.UtcNow.AddDays(-2);
        string owner = NewId(), other = NewId();
        byte[] mOwner = BuildRootMeta(owner), mOther = BuildRootMeta(other), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, other, null, 0, "", mOther, old, addBrain: false);
        SeedModernSession(e, owner, null, 0, "", mOwner, old, addBrain: false);
        SeedModernSession(e, Second, owner, 1, "worker", mChild, old, addBrain: true);
        var hub = new List<(string, byte[], bool)>
        {
            (other, mOther, false),
            (owner, mOwner, false),
            (Second, mChild, false)
        };
        WriteHub(e, hub);

        var opts = new CleanupOptions
        {
            UseRecycleBin = useRecycle,
            IncludeDeletedTrees = true,
            AutoMode = false,
            GraceMinutes = 0,
            Notify = false
        };
        _ = e.Scan(opts);
        VanishRoot(e, owner, hub);
        now++;
        opts.ConfirmedDeletedRoots.Add(owner);
        var approved = e.Scan(opts);
        FaultRunner.Assert(approved.TargetConvIdsForDb.Contains(Second)
            && approved.MissingRoots.Count == 1
            && approved.MissingRoots[0].LastPresentRevision > 0,
            "Setup must witness owner and approve Second");

        string historyFile = Directory.GetFiles(Path.Combine(e.SelfDir, "cache"), "root-history-*.json").Single();
        return (e, owner, other, old, hub, opts, approved, historyFile);
    }

    // ==================== GROUP A ====================

    private static void A_IndependentSecondEngineObservation(string root, bool useRecycle)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 100;
        var (e, owner, other, old, hub, opts, approved, historyFile) = SetupWitnessedMissingRoot(root, useRecycle, ref now, () => now);
        long approvedLastPresent = approved.MissingRoots[0].LastPresentUtc!.Value.ToUnixTimeSeconds();

        var observer = CloneObserverEngine(e, () => now);
        byte[] mOwner = BuildRootMeta(owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old, addBrain: false);
        hub.Add((owner, mOwner, false));
        WriteHub(e, hub);
        now++;
        var obsPresent = observer.ScanUncached(new CleanupOptions(), persistHistory: true);
        FaultRunner.Assert(!obsPresent.DbLoadFailed && !obsPresent.HistoryUnavailable, "Observer present scan must succeed");

        VanishRoot(e, owner, hub);
        now++;
        var obsGone = observer.ScanUncached(new CleanupOptions(), persistHistory: true);
        FaultRunner.Assert(!obsGone.DbLoadFailed && !obsGone.HistoryUnavailable, "Observer absent scan must succeed");

        using (var doc = JsonDocument.Parse(File.ReadAllBytes(historyFile)))
        {
            bool hasNewer = doc.RootElement.EnumerateObject().Any(p =>
                p.Value.GetProperty("LastPresent").GetInt64() > approvedLastPresent
                && p.Value.GetProperty("FirstAbsent").GetInt64() == now);
            FaultRunner.Assert(hasNewer, "Independent second engine must write newer observation");
        }

        var res = e.Apply(approved, opts);
        FaultRunner.Assert(res.ExitCode == 0 && res.Verification is { Passed: true }
            && !File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 0 && CountSummaryRow(e, other) == 1,
            $"Updated observations must not veto an unchanged group (rc={res.ExitCode})");
    }

    private static void A_CorruptedAndTruncatedHistory(string root, bool useRecycle)
    {
        foreach (string mode in new[] { "corrupted", "truncated" })
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 100;
            var (e, _, other, _, _, opts, approved, historyFile) =
                SetupWitnessedMissingRoot(Path.Combine(root, mode), useRecycle, ref now, () => now);

            byte[] original = File.ReadAllBytes(historyFile);
            if (mode == "corrupted")
                File.WriteAllText(historyFile, "{not-valid-json", Encoding.UTF8);
            else
                File.WriteAllBytes(historyFile, original[..(original.Length / 2)]);

            var res = e.Apply(approved, opts);
            FaultRunner.Assert(res.ExitCode == 0 && res.Verification is { Passed: true }
                && !File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 0 && CountSummaryRow(e, other) == 1,
                $"{mode}: history does not control deletion of the confirmed group (rc={res.ExitCode})");
        }
    }

    private static void A_PositiveControl_ValidConfirmation(string root, bool useRecycle)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 100;
        var (e, _, other, _, _, opts, approved, _) = SetupWitnessedMissingRoot(root, useRecycle, ref now, () => now);

        var res = e.Apply(approved, opts);
        FaultRunner.Assert(res.ExitCode == 0 && res.Verification is { Passed: true },
            $"Positive control valid confirmation must succeed cleanly (rc={res.ExitCode}, verify={res.Verification?.Summary})");
        FaultRunner.Assert(!File.Exists(DbPath(e, Second)) && !Directory.Exists(BrainPath(e, Second)), "Child files must be cleaned");
        FaultRunner.Assert(CountSummaryRow(e, Second) == 0, "Child summary row must be removed");
        FaultRunner.Assert(File.Exists(DbPath(e, other)) && CountSummaryRow(e, other) == 1, "Unrelated session must stay intact");
        FaultRunner.Assert(!File.Exists(e.MarkerPath), "Clean completion must clear MarkerPath");
    }

    // ==================== GROUP B ====================

    private static (CleanerEngine Engine, string Owner, string Other, DateTime Old,
        List<(string Id, byte[] InnerMeta, bool Archived)> Hub, CleanupOptions Opts)
        SetupTwoIdleChildren(string root, bool useRecycle, bool secondHasBrain = true, ClientProfile profile = ClientProfile.Desktop)
    {
        var e = CreateIsolatedEngine(root, profile);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        CreateModernSummariesSchema(e.SummariesDbPath);

        DateTime old = DateTime.UtcNow.AddDays(-21);
        string owner = NewId(), other = NewId();
        byte[] mOwner = BuildRootMeta(owner), mOther = BuildRootMeta(other), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, other, null, 0, "", mOther, old, addBrain: false);
        SeedModernSession(e, owner, null, 0, "", mOwner, old, addBrain: false);
        SeedModernSession(e, First, owner, 1, "w1", mChild, old, addBrain: true);
        SeedModernSession(e, Second, owner, 1, "w2", mChild, old, addBrain: secondHasBrain);
        var hub = new List<(string, byte[], bool)>
        {
            (other, mOther, false),
            (owner, mOwner, false),
            (First, mChild, false),
            (Second, mChild, false)
        };
        WriteHub(e, hub);

        var opts = new CleanupOptions { UseRecycleBin = useRecycle, GraceMinutes = 0, Notify = false };
        return (e, owner, other, old, hub, opts);
    }

    private static void CheckMissingExpiry(string root, bool scheduled)
    {
        var (e, owner, other, _, hub, opts) = SetupTwoIdleChildren(root, useRecycle: true);
        VanishRoot(e, owner, hub);
        string liveChild = NewId();
        byte[] meta = BuildChildMeta(other, other);
        DateTime tenDays = DateTime.UtcNow.AddDays(-10);
        SeedModernSession(e, liveChild, other, 1, "live", meta, tenDays);
        hub.Add((liveChild, meta, false));
        WriteHub(e, hub);
        File.SetLastWriteTimeUtc(DbPath(e, Second), tenDays);
        var preview = e.Scan(opts);
        FaultRunner.Assert(preview.TargetConvIdsForDb.SetEquals([First, Second, liveChild]) && preview.MissingRoots.Count == 0
            && preview.Actions.Any(a => a.ConvId == First && a.Category == CleanupCategory.DeletedTrees && a.Reason.Contains("闲置 10 天")),
            "Default scan must use the newest member of the missing group");
        foreach (int days in new[] { 14, 7 })
        {
            opts.IdleDays = days;
            var fast = e.ReevaluateFromSnapshot(opts)!;
            preview = e.Scan(opts);
            FaultRunner.Assert(fast.Timings.FromMemorySnapshot && CleanerEngine.MatchesPreview(fast, preview, opts, false)
                && fast.Actions.Select(a => (CleanupActionKey.From(a), a.Reason)).SequenceEqual(preview.Actions.Select(a => (CleanupActionKey.From(a), a.Reason)))
                && fast.MissingRoots.Select(g => g.MembersHash).SequenceEqual(preview.MissingRoots.Select(g => g.MembersHash))
                && (days == 14 ? preview.TargetConvIdsForDb.Count == 0 && preview.MissingRoots.Single().Children == 2
                    : preview.TargetConvIdsForDb.SetEquals([First, Second, liveChild]) && preview.MissingRoots.Count == 0),
                $"Both branches must follow IdleDays={days} in memory and on disk");
        }
        int rc = scheduled ? SchedulerHelper.RunAutoMode(opts, e, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), (_, _) => { })
            : e.Apply(preview, opts).ExitCode;
        FaultRunner.Assert(rc == 0 && e.VerifyIds([First, Second, liveChild]).Passed && CountSummaryRow(e, other) == 1
            && !File.Exists(e.MarkerPath) && Directory.GetFiles(Path.Combine(root, "sim_recycle_bin"), "*.db").Length == 3,
            $"Cleanup must recycle all three targets and update SQLite and Hub (rc={rc})");
    }

    private static void CheckMissingSiblingVeto(string root)
    {
        var (e, owner, _, old, hub, opts) = SetupTwoIdleChildren(root, useRecycle: true);
        VanishRoot(e, owner, hub);
        var preview = e.Scan(opts);
        FaultRunner.Assert(preview.TargetConvIdsForDb.SetEquals([First, Second]), "Both members should start eligible");
        File.SetLastWriteTimeUtc(DbPath(e, Second), DateTime.UtcNow.AddDays(-2));
        var recent = e.Scan(opts);
        FaultRunner.Assert(recent.TargetConvIdsForDb.Count == 0 && recent.MissingRoots.Single().Children == 2
            && e.Apply(preview, opts).ExitCode == 2 && File.Exists(DbPath(e, First)), "Recent sibling must stop the entire preview");
        File.SetLastWriteTimeUtc(DbPath(e, Second), old);
        void Protected(string cause)
        {
            var scan = e.Scan(opts);
            FaultRunner.Assert(scan.TargetConvIdsForDb.Count == 0 && scan.MissingRoots.Count == 0, cause);
        }
        foreach (string dir in new[] { "", ".user_uploaded", "scratch", "unknown" })
        {
            string folder = Directory.CreateDirectory(Path.Combine(BrainPath(e, Second), dir)).FullName;
            string path = Path.Combine(folder, "draft.txt");
            File.WriteAllText(path, "keep");
            Protected("User data in " + folder);
            File.Delete(path);
            if (dir.Length > 0) Directory.Delete(folder);
            Directory.SetLastWriteTimeUtc(BrainPath(e, Second), old);
        }
        File.WriteAllBytes(DbPath(e, Second) + "-wal", [1]);
        Protected("Nonempty WAL");
        File.Delete(DbPath(e, Second) + "-wal");
        e.AddToKeepList(Second);
        Protected("Whitelisted sibling");
        e.RemoveFromKeepList(Second);
        ExecSql(e.SummariesDbPath, $"UPDATE conversations_fts SET archived=1 WHERE conversation_id='{Second}'");
        Protected("Archived sibling");
        opts.ConfirmedDeletedRoots.Add(owner);
        Protected("Manual confirmation must also respect sibling protections");
    }

    private static bool FirstCompletedAndSecondPending(CleanerEngine e) =>
        !File.Exists(DbPath(e, First)) && !Directory.Exists(BrainPath(e, First)) && File.Exists(DbPath(e, Second));

    private static void B_RefBetween(string root, bool useRecycle, bool detachedType22)
    {
        var (e, _, other, _, _, opts) = SetupTwoIdleChildren(root, useRecycle);
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([First, Second]), "Both targets must be selected initially");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && FirstCompletedAndSecondPending(e))
            {
                // Separate the external write from the preceding directory update on coarse clocks.
                Thread.Sleep(20);
                if (detachedType22)
                    SeedType22Database(e, NewId(), Second);
                else
                    InsertIndexedRef(e, other, Second);
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Ref-between hook must fire between First and Second");
        FaultRunner.Assert(res.ExitCode == 1, $"Ref-between must abort with rc=1 (got {res.ExitCode})");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)) && Directory.Exists(BrainPath(e, Second)), "Second files must be preserved");
        FaultRunner.Assert(CountSummaryRow(e, Second) == 1 && CountSummaryRow(e, other) == 1, "Second and unrelated rows must be preserved");
        FaultRunner.Assert(File.Exists(e.MarkerPath), "Partial abort must leave MarkerPath locked");
    }

    private static void B_NewDependent(string root, bool useRecycle, bool workflow)
    {
        var (e, owner, other, _, hub, opts) = SetupTwoIdleChildren(root, useRecycle);
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([First, Second]), "Both targets must be selected initially");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && FirstCompletedAndSecondPending(e))
            {
                string depId = NewId();
                DateTime fresh = DateTime.UtcNow;
                if (workflow)
                {
                    byte[] mWf = BuildWorkflowMeta(Second, 1);
                    SeedModernSession(e, depId, null, 0, "worker", mWf, fresh, addBrain: true);
                    hub.Add((depId, mWf, false));
                }
                else
                {
                    byte[] mDep = BuildChildMeta(Second, owner);
                    SeedModernSession(e, depId, Second, 2, "worker", mDep, fresh, addBrain: true);
                    hub.Add((depId, mDep, false));
                }
                WriteHub(e, hub);
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "New-dependent hook must fire between First and Second");
        FaultRunner.Assert(res.ExitCode == 1, $"New-dependent must abort with rc=1 (got {res.ExitCode})");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)) && Directory.Exists(BrainPath(e, Second)), "Second files must be preserved");
        FaultRunner.Assert(CountSummaryRow(e, Second) == 1 && CountSummaryRow(e, other) == 1, "Second and unrelated rows must be preserved");
        FaultRunner.Assert(File.Exists(e.MarkerPath), "Partial abort must leave MarkerPath locked");
    }

    private static void B_HubReturn(string root, bool useRecycle)
    {
        var (e, owner, other, _, hub, opts) = SetupTwoIdleChildren(root, useRecycle);
        VanishRoot(e, owner, hub);
        opts.IncludeDeletedTrees = true;
        opts.ConfirmedDeletedRoots.Add(owner);

        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([First, Second]), "Both deleted-tree children must be selected initially");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && FirstCompletedAndSecondPending(e))
            {
                // Missing root reappears ONLY in agyhub_summaries_proto.pb
                hub.Add((owner, BuildRootMeta(owner), false));
                WriteHub(e, hub);
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Hub-return hook must fire between First and Second");
        FaultRunner.Assert(res.ExitCode == 1, $"Hub-return must abort with rc=1 (got {res.ExitCode})");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)) && Directory.Exists(BrainPath(e, Second)), "Second files must be preserved");
        FaultRunner.Assert(CountSummaryRow(e, Second) == 1 && CountSummaryRow(e, other) == 1, "Second and unrelated rows must be preserved");
        FaultRunner.Assert(File.Exists(e.MarkerPath), "Partial abort must leave MarkerPath locked");
    }

    private static void B_WorkBetween(string root, bool useRecycle, bool brandNewBrain)
    {
        var (e, _, other, _, _, opts) = SetupTwoIdleChildren(root, useRecycle, secondHasBrain: !brandNewBrain);
        if (brandNewBrain)
            FaultRunner.Assert(!Directory.Exists(BrainPath(e, Second)), "Brand-new brain test starts without brain/Second");

        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([First, Second]), "Both targets must be selected initially");

        string deliverable = Path.Combine(BrainPath(e, Second), "deliverable.md");
        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && FirstCompletedAndSecondPending(e))
            {
                Directory.CreateDirectory(BrainPath(e, Second));
                File.WriteAllText(deliverable, "important user deliverable", Encoding.UTF8);
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Work-between hook must fire between First and Second");
        FaultRunner.Assert(res.ExitCode == 1, $"Work-between must abort with rc=1 (got {res.ExitCode})");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)), "Second.db must be preserved");
        FaultRunner.Assert(File.Exists(deliverable), "New deliverable must be preserved");
        FaultRunner.Assert(CountSummaryRow(e, Second) == 1 && CountSummaryRow(e, other) == 1, "Second and unrelated rows must be preserved");
        FaultRunner.Assert(File.Exists(e.MarkerPath), "Partial abort must leave MarkerPath locked");
    }

    private static void B_IntraGroupConflict_BrainDeliverableAfterDbDeleted(string root)
    {
        var (e, _, other, _, _, opts) = SetupTwoIdleChildren(root, useRecycle: false, secondHasBrain: true);
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([First, Second]), "Both targets must be selected initially");

        string deliverable = Path.Combine(BrainPath(e, Second), "deliverable.md");
        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && !File.Exists(DbPath(e, Second)) && Directory.Exists(BrainPath(e, Second)))
            {
                File.WriteAllText(deliverable, "intra-group user work", Encoding.UTF8);
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Intra-group hook must fire after Second.db is deleted and before brain/Second is deleted");
        FaultRunner.Assert(res.ExitCode == 1, $"Intra-group conflict must abort with rc=1 (got {res.ExitCode})");
        FaultRunner.Assert(!File.Exists(DbPath(e, Second)), "Second.db was already deleted before intra-group conflict");
        FaultRunner.Assert(Directory.Exists(BrainPath(e, Second)) && File.Exists(deliverable),
            "brain/Second and deliverable must be preserved");
        FaultRunner.Assert(CountSummaryRow(e, Second) == 1 && CountSummaryRow(e, First) == 1 && CountSummaryRow(e, other) == 1,
            "SQLite index must remain untouched on intra-group abort");
        FaultRunner.Assert(File.Exists(e.MarkerPath), "Intra-group partial completion must leave MarkerPath locked");
    }

    // ==================== GROUP C ====================

    private static void C_PreExistingUnexpectedForeignKey(string root, bool useRecycle)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        ExecSql(e.SummariesDbPath, """
            CREATE TABLE conversation_summaries(
                conversation_id TEXT PRIMARY KEY, parent_conversation_id TEXT, nesting_depth INTEGER,
                agent_name TEXT, title TEXT, status TEXT, not_fully_idle INTEGER, killed INTEGER,
                source TEXT, last_modified_time TEXT, last_user_input_time TEXT, raw_summary BLOB
            );
            CREATE TABLE conversations_fts(conversation_id TEXT, archived INTEGER);
            CREATE TABLE conversation_parents(
                conversation_id TEXT, parent_id TEXT,
                FOREIGN KEY(conversation_id) REFERENCES conversation_summaries(conversation_id) ON DELETE CASCADE
            );
            """);

        DateTime old = DateTime.UtcNow.AddDays(-21);
        string owner = NewId(), other = NewId();
        byte[] mOwner = BuildRootMeta(owner), mOther = BuildRootMeta(other), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, other, null, 0, "", mOther, old, addBrain: false);
        SeedModernSession(e, owner, null, 0, "", mOwner, old, addBrain: false);
        SeedModernSession(e, First, owner, 1, "w1", mChild, old, addBrain: true);
        SeedModernSession(e, Second, owner, 1, "w2", mChild, old, addBrain: true);
        WriteHub(e, [(other, mOther, false), (owner, mOwner, false), (First, mChild, false), (Second, mChild, false)]);

        var opts = new CleanupOptions { UseRecycleBin = useRecycle, GraceMinutes = 0 };
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([First, Second]), "Both targets selected before pre-file FK check");

        var res = e.Apply(scan, opts);
        FaultRunner.Assert(res.ExitCode == 2, $"Unexpected FK must reject before first file with rc=2 (got {res.ExitCode})");
        FaultRunner.Assert(File.Exists(DbPath(e, First)) && File.Exists(DbPath(e, Second)), "Zero files may be touched");
        FaultRunner.Assert(CountSummaryRow(e, First) == 1 && CountSummaryRow(e, Second) == 1 && CountSummaryRow(e, other) == 1,
            "All summary rows must remain intact");
        FaultRunner.Assert(!File.Exists(e.MarkerPath), "Pre-file FK rejection must NOT create MarkerPath");
    }

    // ==================== GROUP D ====================

    private static void D_NonEmptyWalEntersMidBatch(string root, bool useRecycle)
    {
        var (e, _, other, _, _, opts) = SetupTwoIdleChildren(root, useRecycle);
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([First, Second]), "Both targets must be selected");

        string walPath = DbPath(e, Second) + "-wal";
        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && FirstCompletedAndSecondPending(e))
            {
                File.WriteAllBytes(walPath, new byte[128]);
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Non-empty WAL hook must fire between First and Second");
        FaultRunner.Assert(res.ExitCode == 1, $"Non-empty WAL entering mid-batch must abort with rc=1 (got {res.ExitCode})");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)) && File.Exists(walPath) && Directory.Exists(BrainPath(e, Second)),
            "Second.db, WAL, and brain must be preserved");
        FaultRunner.Assert(CountSummaryRow(e, Second) == 1 && CountSummaryRow(e, other) == 1, "Summary rows must remain intact");
        FaultRunner.Assert(File.Exists(e.MarkerPath), "Partial abort must leave MarkerPath locked");
    }

    // ==================== P1 ====================

    private static (CleanerEngine Engine, string Owner, string Other, DateTime Old,
        List<(string Id, byte[] InnerMeta, bool Archived)> Hub, CleanupOptions Opts)
        SetupSchedulerFixture(string root, bool useRecycle, bool corruptOtherRef, bool addCache = false)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        CreateModernSummariesSchema(e.SummariesDbPath);

        DateTime old = DateTime.UtcNow.AddDays(-21);
        string owner = NewId(), other = NewId();
        byte[] mOwner = BuildRootMeta(owner), mOther = BuildRootMeta(other), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, other, null, 0, "", mOther, old, addBrain: false);
        SeedModernSession(e, owner, null, 0, "", mOwner, old, addBrain: false);
        SeedModernSession(e, Second, owner, 1, "worker", mChild, old, addBrain: true);
        var hub = new List<(string, byte[], bool)>
        {
            (other, mOther, false),
            (owner, mOwner, false),
            (Second, mChild, false)
        };
        WriteHub(e, hub);

        if (corruptOtherRef)
            ExecSql(DbPath(e, other), "INSERT INTO parent_references VALUES (0, X'FF');");

        if (addCache)
        {
            string cacheDir = Path.Combine(e.AppDataAgy, "Cache");
            Directory.CreateDirectory(cacheDir);
            string cacheFile = Path.Combine(cacheDir, "c1.dat");
            File.WriteAllText(cacheFile, "cache-payload", Encoding.UTF8);
            File.SetLastWriteTimeUtc(cacheFile, old);
            Directory.SetLastWriteTimeUtc(cacheDir, old);
        }

        var opts = new CleanupOptions
        {
            UseRecycleBin = useRecycle,
            IncludeSubagents = true,
            IncludeCaches = addCache,
            IncludeVacuum = true,
            AutoMode = true,
            IntervalDays = 7,
            GraceMinutes = 0,
            Notify = false
        };
        return (e, owner, other, old, hub, opts);
    }

    private static void P1_UnverifiedRefsZeroTargets_RetriesNextDay(string root, bool useRecycle)
    {
        var (e, _, other, _, _, opts) = SetupSchedulerFixture(root, useRecycle, corruptOtherRef: true);
        var probe = e.ScanUncached(opts);
        FaultRunner.Assert(probe.HasUnverifiedIndexedRefs && probe.TargetConvIdsForDb.Count == 0,
            "Unverified ref must suppress session targets to 0");

        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int rc1 = SchedulerHelper.RunAutoMode(opts, e, t0, (_, _) => { });
        FaultRunner.Assert(rc1 == 1, $"Blocked auto run must return rc=1 (got {rc1})");
        FaultRunner.Assert(SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == 0, "LastFullCleanTs must remain 0");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 1, "Session must be preserved");

        ExecSql(DbPath(e, other), "DELETE FROM parent_references;");
        int rc2 = SchedulerHelper.RunAutoMode(opts, e, t0 + 86401, (_, _) => { });
        FaultRunner.Assert(rc2 == 0, $"Next-day retry after ref clears must succeed with rc=0 (got {rc2})");
        FaultRunner.Assert(!File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 0, "Session must be cleaned on retry");
        FaultRunner.Assert(SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs > 0, "LastFullCleanTs must advance after clean retry");
    }

    private static void CheckCacheOnlyWal(string root)
    {
        var (e, _, other, _, _, opts) = SetupSchedulerFixture(root, true, corruptOtherRef: false, addCache: true);
        string wal = DbPath(e, other) + "-wal";
        File.WriteAllBytes(wal, [1, 2, 3]);
        var plan = e.Scan(opts);
        FaultRunner.Assert(plan.HasUnverifiedIndexedRefs && plan.TargetConvIdsForDb.Count == 0, "expected cache only");
        var result = e.Apply(plan, opts);
        FaultRunner.Assert(result.Verification is { Passed: true, TargetIds: 0 }
            && !Directory.Exists(Path.Combine(e.AppDataAgy, "Cache")) && !File.Exists(e.MarkerPath)
            && File.Exists(wal) && File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 1,
            "unrelated WAL must not lock verified cache cleanup or change sessions");
    }

    private static void CheckMissingMarker(string root)
    {
        var (e, _, _, _, _, opts) = SetupSchedulerFixture(root, false, corruptOtherRef: false);
        bool removed = false;
        var res = e.Apply(e.Scan(opts), opts, onProgress: (_, _, label) =>
        {
            if (removed || !label.StartsWith("正在复扫并核对", StringComparison.Ordinal)) return;
            FaultRunner.Assert(File.Exists(e.MarkerPath), "expected an active marker");
            File.Delete(e.MarkerPath);
            removed = true;
        });
        FaultRunner.Assert(removed && res.ExitCode == 1 && res.FailCount > 0
            && res.Verification is { Passed: false } && SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == 0,
            "an unexpectedly missing marker must not count as a verified full clean");
    }

    private static void CheckCacheOnlyMarker(string root, bool replaceMarker)
    {
        var (e, _, _, _, _, opts) = SetupSchedulerFixture(root, false, corruptOtherRef: true, addCache: true);
        string cacheDir = Path.Combine(e.AppDataAgy, "Cache");
        string newItem = Path.Combine(cacheDir, "recreated.dat");
        bool injected = false;
        var plan = e.Scan(opts);
        FaultRunner.Assert(plan.HasUnverifiedIndexedRefs && plan.Actions.Count > 0, "expected cache-only plan");
        var res = e.Apply(plan, opts, onProgress: (_, _, label) =>
        {
            if (injected || !label.StartsWith("正在复扫并核对", StringComparison.Ordinal)) return;
            FaultRunner.Assert(File.Exists(e.MarkerPath) && !Directory.Exists(cacheDir), "expected finished cache and intent marker");
            injected = true;
            if (replaceMarker) File.WriteAllText(e.MarkerPath, "different-batch");
            else
            {
                Directory.CreateDirectory(cacheDir);
                File.WriteAllText(newItem, "new-work");
            }
        });
        FaultRunner.Assert(injected && res.ExitCode == 1 && res.Verification is { Passed: false }
            && File.Exists(e.MarkerPath), "verification must remain incomplete and locked");
        FaultRunner.Assert(replaceMarker ? File.ReadAllText(e.MarkerPath) == "different-batch"
            : File.ReadAllText(newItem) == "new-work" && res.Verification!.RemainingPaths > 0,
            "preserve the replacement marker or the recreated cache");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 1
            && SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == 0, "must not advance or clean sessions");
    }

    private static void P1_PartialCacheSuccessWithUnverifiedRefs(string root, bool useRecycle)
    {
        var (e, _, other, _, _, opts) = SetupSchedulerFixture(root, useRecycle, corruptOtherRef: true, addCache: true);
        string cacheFile = Path.Combine(e.AppDataAgy, "Cache", "c1.dat");
        FaultRunner.Assert(File.Exists(cacheFile), "Cache fixture must exist before run");

        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int rc1 = SchedulerHelper.RunAutoMode(opts, e, t0, (_, _) => { });
        FaultRunner.Assert(rc1 == 1, $"Partial cache cleanup with HasUnverifiedIndexedRefs must still return rc=1 (got {rc1})");
        FaultRunner.Assert(!File.Exists(cacheFile), "Safe browser cache must be cleaned even while session cleanup is paused");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 1, "Session must remain preserved");
        FaultRunner.Assert(SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == 0,
            "LastFullCleanTs must NOT be updated when only caches succeeded while HasUnverifiedIndexedRefs was true");

        ExecSql(DbPath(e, other), "DELETE FROM parent_references;");
        int rc2 = SchedulerHelper.RunAutoMode(opts, e, t0 + 86401, (_, _) => { });
        FaultRunner.Assert(rc2 == 0, $"Retry after ref clears must return rc=0 (got {rc2})");
        FaultRunner.Assert(!File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 0, "Session must clean on retry");
        FaultRunner.Assert(SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs > 0, "LastFullCleanTs must update on full retry success");
    }

    private static void P1_PriorLastFullCleanPreservedAcrossBlockedDays(string root, bool useRecycle)
    {
        var (e, _, other, _, _, opts) = SetupSchedulerFixture(root, useRecycle, corruptOtherRef: true);
        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        double priorTs = t0 - 8 * 86400;
        SchedulerHelper.SaveState(e.SelfDir, new SchedulerState
        {
            LastFullCleanTs = priorTs,
            LastFullCleanAt = "2026-01-01 00:00:00",
            LastRunStatus = "full_clean_ok"
        });

        int rc1 = SchedulerHelper.RunAutoMode(opts, e, t0, (_, _) => { });
        FaultRunner.Assert(rc1 == 1 && SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == priorTs && File.Exists(DbPath(e, Second)),
            $"Day 1 blocked must preserve priorTs (rc={rc1})");

        int rc2 = SchedulerHelper.RunAutoMode(opts, e, t0 + 86401, (_, _) => { });
        FaultRunner.Assert(rc2 == 1 && SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == priorTs && File.Exists(DbPath(e, Second)),
            $"Day 2 blocked must preserve priorTs (rc={rc2})");

        ExecSql(DbPath(e, other), "DELETE FROM parent_references;");
        int rc3 = SchedulerHelper.RunAutoMode(opts, e, t0 + 2 * 86401, (_, _) => { });
        FaultRunner.Assert(rc3 == 0, $"Day 3 after ref clears must succeed with rc=0 (got {rc3})");
        FaultRunner.Assert(!File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 0, "Session must clean on day 3");
        FaultRunner.Assert(SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs > priorTs,
            "LastFullCleanTs must advance beyond priorTs on day 3");
    }

    private static void P1_InterruptedLockWithUnverifiedRefs(string root, bool useRecycle)
    {
        var (e, _, _, _, _, opts) = SetupSchedulerFixture(root, useRecycle, corruptOtherRef: true, addCache: true);
        string cacheFile = Path.Combine(e.AppDataAgy, "Cache", "c1.dat");
        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        double priorTs = t0 - 8 * 86400;
        SchedulerHelper.SaveState(e.SelfDir, new SchedulerState { LastFullCleanTs = priorTs });
        Directory.CreateDirectory(Path.GetDirectoryName(e.MarkerPath)!);
        File.WriteAllText(e.MarkerPath, "{\"status\":\"interrupted\"}", Encoding.UTF8);

        int rc = SchedulerHelper.RunAutoMode(opts, e, t0, (_, _) => { });
        FaultRunner.Assert(rc == 2, $"Interrupted lock + unverified refs must return rc=2 (got {rc})");
        FaultRunner.Assert(File.Exists(DbPath(e, Second)) && File.Exists(cacheFile), "No session or cache files may be deleted");
        FaultRunner.Assert(SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == priorTs, "LastFullCleanTs must remain unchanged");
    }

    private static void P1_NormalCleanAdvancesTimestampAndSkips(string root, bool useRecycle)
    {
        var (e, owner, other, old, hub, opts) = SetupSchedulerFixture(root, useRecycle, corruptOtherRef: false);
        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        int rc1 = SchedulerHelper.RunAutoMode(opts, e, t0, (_, _) => { });
        FaultRunner.Assert(rc1 == 0, $"Normal auto clean must return rc=0 (got {rc1})");
        FaultRunner.Assert(!File.Exists(DbPath(e, Second)) && CountSummaryRow(e, Second) == 0, "Initial idle child must be cleaned");
        double tsAfterClean = SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs;
        FaultRunner.Assert(tsAfterClean > 0, "Normal clean must advance LastFullCleanTs");

        // Add another idle child and run again the next day (within 7-day interval) -> MUST skip!
        byte[] mFirst = BuildChildMeta(owner, owner);
        SeedModernSession(e, First, owner, 1, "worker2", mFirst, old, addBrain: true);
        hub.RemoveAll(x => string.Equals(x.Id, Second, StringComparison.OrdinalIgnoreCase));
        hub.Add((First, mFirst, false));
        WriteHub(e, hub);

        int rc2 = SchedulerHelper.RunAutoMode(opts, e, t0 + 86401, (_, _) => { });
        FaultRunner.Assert(rc2 == 0, $"In-interval run must return rc=0 (got {rc2})");
        FaultRunner.Assert(File.Exists(DbPath(e, First)) && CountSummaryRow(e, First) == 1,
            "Next-day run within 7-day interval must NOT delete new idle child");
        FaultRunner.Assert(SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == tsAfterClean,
            "In-interval skip must not alter LastFullCleanTs");
        FaultRunner.Assert(File.Exists(DbPath(e, other)) && CountSummaryRow(e, other) == 1, "Unrelated root must remain intact");
    }
}
