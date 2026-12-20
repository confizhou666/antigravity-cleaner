using System.IO;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

internal static partial class SelfTest
{
    internal static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("回归失败 " + label);
        Console.WriteLine("[SAFETY_PASS] " + label);
    }

    // Only synthetic roots are passed to the engine. No shell recycle operation is invoked.
    private static void RunSafetyRegressions(string tmpRoot, Action<CleanerEngine>? checkUi)
    {
        var root = Path.Combine(tmpRoot, "regression");
        var engine = new CleanerEngine(Path.Combine(root, "self"), Path.Combine(root, "gemini"),
            Path.Combine(root, "app"), Path.Combine(root, "old"), Path.Combine(root, "updates"))
        {
            TestRunningProcesses = () => []
        };
        foreach (var dir in new[] { engine.SelfDir, engine.ConvDir, engine.BrainDir, engine.AnnotDir, engine.LocalUpdater })
            Directory.CreateDirectory(dir);
        string id = Guid.NewGuid().ToString("D");
        string file = Path.Combine(engine.ConvDir, id + ".db");
        string workspace = Path.Combine(engine.BrainDir, id);
        Directory.CreateDirectory(workspace);
        string logs = Path.Combine(workspace, ".system_generated", "logs");
        Directory.CreateDirectory(logs);
        string note = Path.Combine(logs, "transcript.jsonl");
        File.WriteAllText(note, "retain");
        LegacyConversationFixture.Create(file, id);
        byte[] fixtureBytes = File.ReadAllBytes(file);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var missing = engine.Scan(opts);
        Check(missing.DbLoadFailed && missing.Actions.Count == 0 && missing.TargetConvIdsForDb.Count == 0,
            "缺少汇总库时保留无标注的会话和工作区");
        string annotation = Path.Combine(engine.AnnotDir, id + ".pbtxt");
        File.WriteAllText(annotation, "archived: true\n");
        Check(engine.Scan(opts).Actions.Count == 0, "归档标注不能绕过索引锁");

        long Sql(string query, string? path = null)
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = path ?? engine.SummariesDbPath,
                Pooling = false, Mode = path == null ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly };
            using var db = new SqliteConnection(cs.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = query;
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0);
        }
        Sql("""
            CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY,
                parent_conversation_id TEXT, nesting_depth INTEGER, agent_name TEXT, title TEXT,
                status TEXT, not_fully_idle INTEGER, killed INTEGER, source TEXT, last_modified_time TEXT);
            ALTER TABLE conversation_summaries ADD COLUMN last_user_input_time TEXT;
            CREATE TABLE conversations_fts(conversation_id TEXT, archived INTEGER);
            CREATE TABLE conversation_parents(conversation_id TEXT, parent_id TEXT);
            """);
        var empty = engine.Scan(opts);
        Check(empty.DbLoadFailed && empty.Actions.Count == 0, "空汇总表不会产生整批孤儿会话");
        string parent = Guid.NewGuid().ToString("D");
        string parentFile = Path.Combine(engine.ConvDir, parent + ".db");
        string child = Guid.NewGuid().ToString("D");
        string childFile = Path.Combine(engine.ConvDir, child + ".db");
        var past = DateTime.UtcNow.AddDays(-9);
        string Stamp(int days) => DateTime.UtcNow.AddDays(-days).ToString("O");
        void TouchPast()
        {
            foreach (string path in new[] { file, annotation, note })
                if (File.Exists(path)) File.SetLastWriteTimeUtc(path, past);
            if (!Directory.Exists(workspace)) return;
            Directory.SetLastWriteTimeUtc(logs, past);
            Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(logs)!, past);
            Directory.SetLastWriteTimeUtc(workspace, past);
        }
        Sql($"""
            INSERT INTO conversation_summaries(conversation_id,parent_conversation_id,nesting_depth,agent_name,status,last_modified_time)
                VALUES ('{id}','{parent}',1,'worker','CASCADE_RUN_STATUS_IDLE','{Stamp(9)}');
            INSERT INTO conversations_fts VALUES ('{id}',1);
            INSERT INTO conversation_parents VALUES ('{id}','{parent}');
            INSERT INTO conversation_summaries(conversation_id,nesting_depth,status,last_modified_time)
                VALUES ('{parent}',0,'CASCADE_RUN_STATUS_IDLE','{Stamp(1)}');
            """);
        LegacyConversationFixture.Create(parentFile, parent);
        TouchPast();
        bool Selected() => engine.Scan(opts).TargetConvIdsForDb.Contains(id);
        Check(!Selected(), "归档子会话即使过期也保留");
        File.Delete(annotation);
        Sql($"UPDATE conversations_fts SET archived=0; UPDATE conversation_summaries SET last_modified_time='{Stamp(6)}', killed=1 WHERE conversation_id='{id}'");
        Check(!Selected(), "零复用与终止标志均不能绕过 7 天");
        Sql($"UPDATE conversation_summaries SET last_modified_time='{Stamp(7)}' WHERE conversation_id='{id}'");
        File.WriteAllText(file, "synthetic");
        TouchPast();
        var unverifiable = engine.Scan(opts);
        Check(unverifiable.HasUnverifiedIndexedRefs && unverifiable.TargetConvIdsForDb.Count == 0,
            "旧版汇总中的不可读会话库必须暂停清理");
        File.WriteAllBytes(file, fixtureBytes);
        TouchPast();
        Check(Selected() && engine.Scan(new CleanupOptions { IdleDays = 14 }).TargetConvIdsForDb.Count == 0,
            "满 7 天才进入默认范围，14 天策略继续保留");
        Sql($"UPDATE conversation_summaries SET last_user_input_time='{Stamp(2)}' WHERE conversation_id='{id}'");
        Check(!Selected(), "用户输入时间晚于摘要时重新计时");
        Sql("UPDATE conversation_summaries SET last_user_input_time=NULL");
        foreach (var flag in new[] { "pinned", "starred" })
        {
            File.WriteAllText(annotation, flag + ": true");
            TouchPast();
            Check(!Selected(), $"即使已过期也保留 {flag} 会话");
            File.Delete(annotation);
        }
        var project = Path.Combine(engine.WorktreesDir, id);
        Directory.CreateDirectory(project);
        var script = Path.Combine(project, "project.cs");
        File.WriteAllText(script, "keep");
        Check(!Selected(), "非空 worktree 保留");
        File.Delete(script);
        Directory.Delete(project);
        string deliverable = Path.Combine(workspace, "notes.md");
        File.WriteAllText(deliverable, "keep");
        File.SetLastWriteTimeUtc(deliverable, past);
        TouchPast();
        Check(!Selected(), "包含未知工作文件的旧分支受保护");
        File.Delete(deliverable);
        TouchPast();
        File.SetLastWriteTimeUtc(note, DateTime.UtcNow);
        Check(!Selected(), "工作区近期写入会重置闲置时间");
        TouchPast();
        string wal = file + "-wal";
        File.WriteAllText(wal, "new turn");
        Check(!Selected(), "新 WAL 写入阻止过期清理");
        File.SetLastWriteTimeUtc(wal, past);
        Check(!Selected(), "旧版汇总库也必须保留非空 WAL，即便早已过期");
        File.Delete(wal);
        Sql($"UPDATE conversation_summaries SET last_modified_time='unknown' WHERE conversation_id='{id}'");
        Check(!Selected(), "缺少可靠活动时间时保留");
        Sql($"UPDATE conversation_summaries SET last_modified_time='{Stamp(9)}',not_fully_idle=1 WHERE conversation_id='{id}'");
        Check(!Selected(), "未完全结束的子会话受保护");
        Sql($"UPDATE conversation_summaries SET not_fully_idle=0; UPDATE conversation_parents SET parent_id='{child}'");
        Check(engine.Scan(opts).DbLoadFailed && !Selected(), "父子索引冲突触发安全锁");
        Sql($"UPDATE conversation_parents SET parent_id='{parent}'");
        Check(engine.AddToKeepList(parent) && !Selected() && engine.RemoveFromKeepList(parent),
            "主对话白名单保护子树");
        var rootAnnot = Path.Combine(engine.AnnotDir, parent + ".pbtxt");
        File.WriteAllText(rootAnnot, "archived: true");
        Check(!Selected(), "归档主对话保护完整分支");
        File.Delete(rootAnnot);
        Sql($"""
            INSERT INTO conversation_summaries(conversation_id,parent_conversation_id,nesting_depth,status,last_modified_time)
                VALUES ('{child}','{id}',2,'CASCADE_RUN_STATUS_IDLE','{Stamp(1)}');
            """);
        LegacyConversationFixture.Create(childFile, child);
        Check(!Selected(), "活跃后代阻止切断父节点");
        Sql($"DELETE FROM conversation_summaries WHERE conversation_id='{parent}'");
        Check(!Selected() && engine.Scan(opts).MissingRoots.Count == 0, "主对话索引丢失但原文件仍在时保护");
        File.Delete(parentFile);
        var orphan = engine.Scan(opts);
        Check(orphan.MissingRoots.Count == 1 && orphan.TargetConvIdsForDb.Count == 0,
            "同组仍有近期活动，整组默认保留");
        var background = new CleanupOptions { AutoMode = true };
        background.ConfirmedDeletedRoots.Add(parent);
        Check(engine.Scan(background).TargetConvIdsForDb.Count == 0, "近期分组的手动确认不传给巡检");
        opts.ConfirmedDeletedRoots.Add(parent);
        Check(engine.Scan(opts).TargetConvIdsForDb.SetEquals([id, child]),
            "确认删除根节点后递归回收两层子会话，不受 7 天限制");
        Check(engine.AddToKeepList(child) && !Selected() && engine.RemoveFromKeepList(child),
            "白名单后代保护上级关系");
        Sql($"DELETE FROM conversation_summaries WHERE conversation_id='{child}'");
        File.Delete(childFile);
        var preview = engine.Scan(opts);
        Check(!preview.DbLoadFailed && preview.Actions.Any(a => a.TargetPath == file)
            && preview.TargetConvIdsForDb.Contains(id) && preview.MissingRoots.Count == 0, "到期分支不再要求手动确认");
        Check(engine.Scan(background).TargetConvIdsForDb.SetEquals([id]), "巡检自动选择整组到期的分支");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        Check(engine.Apply(preview, opts).ExitCode == 2 && File.Exists(file), "同尺寸会话在确认后被改写时中止");
        TouchPast();
        Check(engine.AddToKeepList(id) && engine.Apply(preview, opts).ExitCode == 2 && File.Exists(file)
            && engine.RemoveFromKeepList(id), "确认后白名单变化会中止执行");
        string extra = Path.Combine(engine.LocalUpdater, "new.tmp");
        File.WriteAllText(extra, "new");

        Check(!engine.Scan(opts).Actions.Any(a => a.TargetPath == extra), "保留近期更新文件");
        File.SetLastWriteTimeUtc(extra, past);
        Check(engine.Apply(preview, opts).ExitCode == 2 && File.Exists(extra) && File.Exists(file),
            "确认后新增目标不会被一并清理");
        File.Delete(extra);

        bool invoked = false;
        var blocked = engine.Deleter.RecycleBatch(Enumerable.Repeat(workspace, 8).ToArray(),
            _ => true, _ => { invoked = true; return (0, false); });
        Check(!invoked && blocked.All(r => !r.Ok) && File.ReadAllText(note) == "retain",
            "模拟目录检查异常，批量回收保留全部文件");
        int calls = 0;
        var cancelled = engine.Deleter.RecycleBatch([file], _ => false,
            _ => { calls++; return (0, true); });
        Check(!cancelled[0].Ok && calls == 1 && File.Exists(file), "模拟系统取消回收，不重试、不转永久删除");
        Check(new CleanupOptions().UseRecycleBin, "默认使用回收站");

        var status = new ScheduledTaskStatus();
        SchedulerHelper.ParseTaskArguments("--auto --interval-days 14 --idle-days 30 --permanent", status);
        Check(status.IntervalDays == 14 && status.IdleDays == 30 && !status.UseRecycleBin && new ScheduledTaskStatus().UseRecycleBin,
            "计划任务仅在明确选择时使用永久删除");

        checkUi?.Invoke(engine);

        const string count = "SELECT count(*) FROM conversation_summaries";
        string backupRoot = Path.Combine(engine.SelfDir, "backups");
        File.WriteAllText(backupRoot, "prevent directory creation");
        var noBackup = engine.Apply(engine.Scan(opts), opts);
        Check(noBackup.ExitCode == 3 && File.Exists(file) && File.Exists(note) && Sql(count) == 1,
            "备份无法创建时中止，保留原文件与索引");
        File.Delete(backupRoot);
        using (var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = engine.Apply(engine.Scan(opts), opts);
            Check(failed.ExitCode == 2 && failed.OkCount == 0 && File.Exists(file) && File.Exists(note) && Sql(count) == 1
                && Sql("SELECT count(*) FROM conversation_parents") == 1
                && Sql("SELECT count(*) FROM conversations_fts") == 1
                && File.Exists(failed.BackupPath) && Sql(count, failed.BackupPath) == 1,
                "文件被占用时三张索引表保持不变，备份可读取");
        }

        File.WriteAllBytes(file, fixtureBytes);
        var remaining = engine.VerifyCleanup(preview, opts, false, _ => { });
        Check(!remaining.Passed && remaining.RemainingPaths > 0 && remaining.RemainingIds == 1,
            "复扫独立检查原路径与三表索引，不因分类变化漏报");
        Sql("CREATE TRIGGER fail_fts BEFORE DELETE ON conversations_fts BEGIN SELECT RAISE(ABORT,'synthetic'); END;");
        var rollback = engine.Apply(engine.Scan(opts), opts);
        Check(rollback.ExitCode == 1 && !File.Exists(file) && Sql(count) == 1
            && Sql("SELECT count(*) FROM conversation_parents") == 1
            && Sql("SELECT count(*) FROM conversations_fts") == 1, "辅助表写入失败时回滚整个索引事务");
        Check(rollback.Verification is { Passed: false, RemainingIds: 1 },
            "索引回滚后复扫检出残留 ID");
        Check(File.Exists(engine.MarkerPath) && engine.Apply(engine.Scan(opts), opts).ExitCode == 2,
            "文件已处理而索引回滚时暂停后续清理");
        engine.InspectInterruption(true);
        Sql("DROP TRIGGER fail_fts");
        File.WriteAllBytes(file, fixtureBytes);
        var ok = engine.Apply(engine.Scan(opts), opts);
        Check(ok.ExitCode == 0 && !File.Exists(file) && Sql(count) == 0
            && Sql("SELECT count(*) FROM conversation_parents") == 0
            && Sql("SELECT count(*) FROM conversations_fts") == 0
            && File.Exists(ok.BackupPath) && Sql(count, ok.BackupPath) == 1, "离线成功路径更新三张表并保留可读备份");
        Check(ok.Verification is { Passed: true, RemainingPaths: 0, RemainingIds: 0, PendingItems: 0 }
            && File.ReadAllText(ok.LogPath!).Contains("[复扫]"), "复扫核实目标消失并写入审计日志");
        var baseline = engine.Scan(opts);
        File.WriteAllText(extra, "new");
        File.SetLastWriteTimeUtc(extra, past);
        var added = engine.VerifyCleanup(baseline, opts, false, _ => { });
        Check(added.PendingItems == 0 && File.ReadAllText(extra) == "new",
            "复扫仅核对本轮目标，保留新出现的文件");
        var partial = engine.VerifyCleanup(preview, opts, true, _ => { });
        Check(partial.DeferredItems > 0 && partial.TargetIds == 0,
            "在线复扫区分延后项与本次核验范围");
        File.Delete(engine.SummariesDbPath);
        var unavailable = engine.VerifyCleanup(preview, opts, false, _ => { });
        Check(!unavailable.Passed && unavailable.RemainingIds == null && unavailable.Error != null,
            "复扫索引不可读时不会报告全部通过");

        // Updater pending/ safety checks: only stale already-installed versions may be reclaimed
        string fakeInstalled = Path.Combine(root, "client", "Antigravity.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeInstalled)!);
        File.WriteAllText(fakeInstalled, "installed");
        string pendingDir = Path.Combine(engine.LocalUpdater, "pending");
        Directory.CreateDirectory(pendingDir);
        string pendingExe = Path.Combine(pendingDir, "Antigravity-x64.exe");
        string pendingInfo = Path.Combine(pendingDir, "update-info.json");
        File.WriteAllText(pendingExe, "pkg");
        File.WriteAllText(pendingInfo, "{}");
        File.SetLastWriteTimeUtc(pendingExe, past);
        File.SetLastWriteTimeUtc(pendingInfo, past);
        engine.InstalledClientExeOverride = fakeInstalled;
        var updOpts = new CleanupOptions { IncludeUpdater = true, IncludeSubagents = false, IncludeDeletedTrees = false, IncludeOrphans = false, IncludeCaches = false, IncludeVacuum = false };
        engine.TestVersionReader = p => p == fakeInstalled ? new Version(2, 41, 1, 0) : new Version(2, 42, 0, 0);
        Check(!engine.Scan(updOpts).Actions.Any(a => a.TargetPath == pendingDir),
            "pending 内为待安装新版本时保留");
        engine.TestVersionReader = p => new Version(2, 41, 1);
        File.SetLastWriteTimeUtc(pendingExe, DateTime.UtcNow);
        Check(!engine.Scan(updOpts).Actions.Any(a => a.TargetPath == pendingDir),
            "pending 不足 24 小时时保留");
        File.SetLastWriteTimeUtc(pendingExe, past);
        string unknownPending = Path.Combine(pendingDir, "notes.txt");
        File.WriteAllText(unknownPending, "keep");
        File.SetLastWriteTimeUtc(unknownPending, past);
        Check(!engine.Scan(updOpts).Actions.Any(a => a.TargetPath == pendingDir),
            "pending 含未知文件时保留");
        File.Delete(unknownPending);
        Check(engine.Scan(updOpts).Actions.Any(a => a.TargetPath == pendingDir && a.Category == CleanupCategory.UpdaterInstallers),
            "已安装同版本的过期 pending 更新缓存纳入清理");
        string asciiJson = System.Text.Json.JsonSerializer.Serialize(new { reason = "同步移除 5 个会话的索引并压缩" });
        Check(asciiJson.All(ch => ch < 128), "CLI JSON 默认纯 ASCII 编码，不受 CP936 控制台乱码影响");

        // Auto-scheduler P1 checks: daily read-only observation during SKIP window & error-only alert policy
        var schedRoot = Path.Combine(tmpRoot, "sched-observe");
        var schedEngine = new CleanerEngine(Path.Combine(schedRoot, "self"), Path.Combine(schedRoot, "gemini"),
            Path.Combine(schedRoot, "app"), Path.Combine(schedRoot, "old"), Path.Combine(schedRoot, "updates"))
        {
            TestRunningProcesses = () => []
        };
        foreach (var d in new[] { schedEngine.SelfDir, schedEngine.ConvDir, schedEngine.BrainDir, schedEngine.AnnotDir })
            Directory.CreateDirectory(d);
        string sDb = schedEngine.SummariesDbPath;
        using (var sConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sDb, Pooling = false }.ToString()))
        {
            sConn.Open();
            using var sCmd = sConn.CreateCommand();
            sCmd.CommandText = """
                CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY,
                    parent_conversation_id TEXT, nesting_depth INTEGER, agent_name TEXT, title TEXT,
                    status TEXT, not_fully_idle INTEGER, killed INTEGER, source TEXT, last_modified_time TEXT,
                    last_user_input_time TEXT, raw_summary BLOB);
                CREATE TABLE conversations_fts(conversation_id TEXT, archived INTEGER);
                CREATE TABLE conversation_parents(conversation_id TEXT, parent_id TEXT);
                """;
            sCmd.ExecuteNonQuery();
        }
        string sRoot = Guid.NewGuid().ToString("D");
        string sChild = Guid.NewGuid().ToString("D");
        byte[] sRootMeta = [0x32, 36, .. System.Text.Encoding.ASCII.GetBytes(sRoot)];
        byte[] sChildMeta = [0x2A, 36, .. System.Text.Encoding.ASCII.GetBytes(sRoot), 0x32, 36, .. System.Text.Encoding.ASCII.GetBytes(sRoot)];
        static byte[] Wrap17(byte[] inner) => [0x8A, 0x01, (byte)inner.Length, .. inner];
        static byte[] HubEntry(string cid, byte[] raw)
        {
            byte[] idPart = [0x0A, 36, .. System.Text.Encoding.ASCII.GetBytes(cid)];
            byte[] valPart = [0x12, (byte)raw.Length, .. raw];
            byte[] row = [.. idPart, .. valPart];
            return [0x0A, (byte)row.Length, .. row];
        }
        byte[] sRootRaw = Wrap17(sRootMeta), sChildRaw = Wrap17(sChildMeta);
        string sOld = DateTime.UtcNow.AddDays(-10).ToString("O");
        using (var sConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sDb, Pooling = false }.ToString()))
        {
            sConn.Open();
            using var sCmd = sConn.CreateCommand();
            sCmd.CommandText = $"""
                INSERT INTO conversation_summaries VALUES ('{sRoot}','',0,'','','CASCADE_RUN_STATUS_IDLE',0,0,'','{sOld}','',@r);
                INSERT INTO conversation_summaries VALUES ('{sChild}','{sRoot}',1,'worker','','CASCADE_RUN_STATUS_IDLE',0,0,'','{sOld}','',@c);
                INSERT INTO conversations_fts VALUES ('{sRoot}',0);
                INSERT INTO conversations_fts VALUES ('{sChild}',0);
                INSERT INTO conversation_parents VALUES ('{sChild}','{sRoot}');
                """;
            sCmd.Parameters.Add("@r", SqliteType.Blob).Value = sRootRaw;
            sCmd.Parameters.Add("@c", SqliteType.Blob).Value = sChildRaw;
            sCmd.ExecuteNonQuery();
        }
        static void SeedConvDb(string dbPath, string cid, byte[] meta, DateTime mtime)
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER);
                INSERT INTO trajectory_meta VALUES ('{cid}',4);
                CREATE TABLE parent_references(idx INTEGER, data BLOB);
                CREATE TABLE trajectory_metadata_blob(data BLOB);
                INSERT INTO trajectory_metadata_blob VALUES (@m);
                """;
            cmd.Parameters.Add("@m", SqliteType.Blob).Value = meta;
            cmd.ExecuteNonQuery();
            File.SetLastWriteTimeUtc(dbPath, mtime);
        }
        SeedConvDb(Path.Combine(schedEngine.ConvDir, sRoot + ".db"), sRoot, sRootMeta, DateTime.UtcNow.AddDays(-10));
        SeedConvDb(Path.Combine(schedEngine.ConvDir, sChild + ".db"), sChild, sChildMeta, DateTime.UtcNow.AddDays(-2));
        string sHub = Path.Combine(schedEngine.AgyDir, "agyhub_summaries_proto.pb");
        File.WriteAllBytes(sHub, [.. HubEntry(sRoot, sRootRaw), .. HubEntry(sChild, sChildRaw)]);

        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string statePath = Path.Combine(schedEngine.SelfDir, "state.json");
        File.WriteAllText(statePath, "{");
        Check(SchedulerHelper.RunAutoMode(new CleanupOptions { AutoMode = true, Notify = false }, schedEngine, t0, (_, _) => { }) == 2
            && File.ReadAllText(statePath) == "{" && File.Exists(Path.Combine(schedEngine.ConvDir, sChild + ".db")),
            "损坏巡检状态不会触发提前清理或覆盖原状态");
        int stateAlerts = 0;
        for (int i = 0; i < 2; i++)
            SchedulerHelper.RunAutoMode(new CleanupOptions { AutoMode = true, Notify = true }, schedEngine, t0, (_, _) => stateAlerts++);
        Check(stateAlerts == 1 && SchedulerHelper.LoadState(schedEngine.SelfDir).StateUnreadable,
            "损坏的巡检记录只提醒一次，界面可区分未配置和读取失败");
        SchedulerHelper.SaveState(schedEngine.SelfDir, new SchedulerState { LastFullCleanTs = t0 - 3600, LastRunStatus = "full_clean_ok" });
        var alerts = new List<string>();
        var errOnlyOpts = new CleanupOptions { AutoMode = true, IntervalDays = 7, Notify = true, NotifyErrorsOnly = true, GraceMinutes = 0 };
        int rcObs1 = SchedulerHelper.RunAutoMode(errOnlyOpts, schedEngine, t0, (t, m) => alerts.Add(t));
        Check(rcObs1 == 0 && alerts.Count == 0
            && File.Exists(Path.Combine(schedEngine.ConvDir, sChild + ".db"))
            && SchedulerHelper.LoadState(schedEngine.SelfDir).LastObserveTs == t0
            && Directory.GetFiles(Path.Combine(schedEngine.SelfDir, "cache"), "root-history-*.json").Length == 1,
            "巡检 SKIP 窗口首次执行每日只读归属观测，不删文件且静默");
        int rcObsSkip = SchedulerHelper.RunAutoMode(errOnlyOpts, schedEngine, t0 + 3600, (t, m) => alerts.Add(t));
        Check(rcObsSkip == 0 && SchedulerHelper.LoadState(schedEngine.SelfDir).LastObserveTs == t0,
            "同一天内重复巡检直接跳过，不重复观测");
        // Remove root during SKIP window; next day's observation must catch the transition without deleting
        using (var sConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sDb, Pooling = false }.ToString()))
        {
            sConn.Open();
            using var sCmd = sConn.CreateCommand();
            sCmd.CommandText = $"DELETE FROM conversation_summaries WHERE conversation_id='{sRoot}'; DELETE FROM conversations_fts WHERE conversation_id='{sRoot}';";
            sCmd.ExecuteNonQuery();
        }
        File.Delete(Path.Combine(schedEngine.ConvDir, sRoot + ".db"));
        File.WriteAllBytes(sHub, HubEntry(sChild, sChildRaw));
        int rcObs2 = SchedulerHelper.RunAutoMode(errOnlyOpts, schedEngine, t0 + 90000, (t, m) => alerts.Add(t));
        var postObs = schedEngine.Scan(new CleanupOptions { DryRunCli = true, GraceMinutes = 0 });
        Check(rcObs2 == 0 && alerts.Count == 0
            && File.Exists(Path.Combine(schedEngine.ConvDir, sChild + ".db"))
            && postObs.MissingRoots.Single().Observation == "disappeared",
            "SKIP 周期次日观测捕获主对话从在册消失，不越权删除");
        // Error-only alert fires on interrupted lock (rate-limited), while --no-notify stays silent
        File.WriteAllText(schedEngine.MarkerPath, "{}");
        int rcBlocked = SchedulerHelper.RunAutoMode(errOnlyOpts, schedEngine, t0 + 180000, (t, m) => alerts.Add(t));
        int rcBlockedRepeat = SchedulerHelper.RunAutoMode(errOnlyOpts, schedEngine, t0 + 183600, (t, m) => alerts.Add(t));
        Check(rcBlocked == 2 && rcBlockedRepeat == 2 && alerts.Count == 1,
            "--notify-errors-only 遇到中断锁发出提醒（统一返回 rc=2）且 24 小时内限流");
        var silentOpts = new CleanupOptions { AutoMode = true, IntervalDays = 7, Notify = false, NotifyErrorsOnly = false, GraceMinutes = 0 };
        SchedulerHelper.SaveState(schedEngine.SelfDir, new SchedulerState { LastFullCleanTs = t0 - 10 * 86400 });
        int rcSilent = SchedulerHelper.RunAutoMode(silentOpts, schedEngine, t0 + 300000, (t, m) => alerts.Add(t));
        Check(rcSilent == 2 && alerts.Count == 1,
            "--no-notify 在中断锁拦截时仍保持完全静默");

        // 3.6.0 permanent regressions: special-char SQLite URI, tightened Partitions/sidecar fence,
        // read-only Hub pre-staging (no split-brain), and ParseCache relation cache invalidation
        string specialUri = SafeDeleter.ToImmutableSqliteUri(Path.Combine(root, "dir#1%20?x", "conv.db"));
        Check(specialUri.StartsWith("file:///", StringComparison.Ordinal)
            && specialUri.Contains("%23", StringComparison.Ordinal)
            && specialUri.Contains("%2520", StringComparison.Ordinal)
            && specialUri.Contains("%3F", StringComparison.Ordinal)
            && specialUri.EndsWith("?immutable=1", StringComparison.Ordinal),
            "3.6.0 · 含 #/%/? 特殊字符路径的 SQLite immutable URI 正确编码");

        string fenceSidecar = Path.Combine(schedEngine.SidecarDir, "state.bin");
        string fenceCookies = Path.Combine(schedEngine.AppDataAgy, "Partitions", "p1", "Cookies");
        string fencePartCache = Path.Combine(schedEngine.AppDataAgy, "Partitions", "p1", "Cache");
        Directory.CreateDirectory(schedEngine.SidecarDir);
        Directory.CreateDirectory(Path.GetDirectoryName(fenceCookies)!);
        Directory.CreateDirectory(fencePartCache);
        File.WriteAllText(fenceSidecar, "keep");
        File.WriteAllText(fenceCookies, "auth");
        bool FenceAllows(string p) { try { schedEngine.Deleter.ValidateTarget(p); return true; } catch (InvalidOperationException) { return false; } }
        Check(!FenceAllows(fenceSidecar)
            && !FenceAllows(fenceCookies)
            && FenceAllows(fencePartCache),
            "3.6.0 · 路径围栏保护 sidecar_data 与 Partitions/Cookies，同时允许 Partitions/Cache");

        // ReadOnly Hub pre-staging must abort BEFORE SQLite commit (zero split-brain)
        string roBase = Path.Combine(root, "ro-hub");
        var roEngine = new CleanerEngine(Path.Combine(roBase, "self"), Path.Combine(roBase, "gemini"),
            Path.Combine(roBase, "appdata"), Path.Combine(roBase, "legacy"), Path.Combine(roBase, "updater"))
        { TestRunningProcesses = () => [] };
        Directory.CreateDirectory(roEngine.ConvDir);
        Directory.CreateDirectory(roEngine.BrainDir);
        string roDb = roEngine.SummariesDbPath;
        string roRoot = Guid.NewGuid().ToString("D");
        string roChild = Guid.NewGuid().ToString("D");
        string roOldTs = DateTime.UtcNow.AddDays(-20).ToString("O");
        byte[] roRootRaw = [138, 1, 38, 50, 36, .. System.Text.Encoding.ASCII.GetBytes(roRoot)];
        byte[] roChildRaw = [138, 1, 76, 42, 36, .. System.Text.Encoding.ASCII.GetBytes(roRoot), 50, 36, .. System.Text.Encoding.ASCII.GetBytes(roRoot)];
        using (var rc = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = roDb, Pooling = false }.ToString()))
        {
            rc.Open();
            using var cmd = rc.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY, parent_conversation_id TEXT,
                    nesting_depth INTEGER, agent_name TEXT, title TEXT, status TEXT, not_fully_idle INTEGER,
                    killed INTEGER, source TEXT, last_modified_time TEXT, last_user_input_time TEXT, raw_summary BLOB);
                CREATE TABLE conversations_fts(conversation_id TEXT, archived INTEGER DEFAULT 0);
                CREATE TABLE conversation_parents(conversation_id TEXT, parent_id TEXT);
                """;
            cmd.ExecuteNonQuery();
            void AddRow(string cid, string pid, int depth, string agent, byte[] raw)
            {
                using var ins = rc.CreateCommand();
                ins.CommandText = "INSERT INTO conversation_summaries VALUES($c,$p,$d,$a,'t','CASCADE_RUN_STATUS_IDLE',0,0,'s',$t,NULL,$r); INSERT INTO conversations_fts VALUES($c,0);";
                ins.Parameters.AddWithValue("$c", cid);
                ins.Parameters.AddWithValue("$p", pid);
                ins.Parameters.AddWithValue("$d", depth);
                ins.Parameters.AddWithValue("$a", agent);
                ins.Parameters.AddWithValue("$t", roOldTs);
                ins.Parameters.AddWithValue("$r", raw);
                ins.ExecuteNonQuery();
                if (!string.IsNullOrEmpty(pid))
                {
                    using var pIns = rc.CreateCommand();
                    pIns.CommandText = "INSERT INTO conversation_parents VALUES($c,$p)";
                    pIns.Parameters.AddWithValue("$c", cid);
                    pIns.Parameters.AddWithValue("$p", pid);
                    pIns.ExecuteNonQuery();
                }
                string cdb = Path.Combine(roEngine.ConvDir, cid + ".db");
                using var cc = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = cdb, Pooling = false }.ToString());
                cc.Open();
                using var ccmd = cc.CreateCommand();
                ccmd.CommandText = "CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER); CREATE TABLE parent_references(data BLOB); CREATE TABLE trajectory_metadata_blob(data BLOB); INSERT INTO trajectory_meta VALUES($c,4); INSERT INTO trajectory_metadata_blob VALUES($m);";
                ccmd.Parameters.AddWithValue("$c", cid);
                ccmd.Parameters.AddWithValue("$m", raw[3..]);
                ccmd.ExecuteNonQuery();
                File.SetLastWriteTimeUtc(cdb, DateTime.UtcNow.AddDays(-20));
            }
            AddRow(roRoot, "", 0, "", roRootRaw);
            AddRow(roChild, roRoot, 1, "sub", roChildRaw);
        }
        static byte[] MakeHubEntry(string cid, byte[] raw)
        {
            byte[] body = [10, 36, .. System.Text.Encoding.ASCII.GetBytes(cid), 18, (byte)raw.Length, .. raw];
            return [10, (byte)body.Length, .. body];
        }
        string roHub = Path.Combine(roEngine.AgyDir, "agyhub_summaries_proto.pb");
        File.WriteAllBytes(roHub, [.. MakeHubEntry(roRoot, roRootRaw), .. MakeHubEntry(roChild, roChildRaw)]);
        var roOpts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var roScan1 = roEngine.Scan(roOpts);
        var roScan2 = roEngine.Scan(roOpts);
        Check(roScan1.TargetConvIdsForDb.SetEquals([roChild]) && roScan2.TargetConvIdsForDb.SetEquals([roChild]),
            "3.6.0 · 预览级关系缓存重复扫描结果与首次扫描一致");
        // Poison file_parse_cache.json with null dictionary values; a fresh engine must not crash
        string poisonedCache = Path.Combine(roEngine.SelfDir, "cache", "file_parse_cache.json");
        Directory.CreateDirectory(Path.GetDirectoryName(poisonedCache)!);
        File.WriteAllText(poisonedCache, "{\"v\":2,\"g\":1,\"p\":{\"bad\":null},\"r\":{\"" + Path.Combine(roEngine.ConvDir, roChild + ".db").Replace("\\", "\\\\") + "\":null}}");
        var roEngineReload = new CleanerEngine(Path.Combine(roBase, "self"), Path.Combine(roBase, "gemini"),
            Path.Combine(roBase, "appdata"), Path.Combine(roBase, "legacy"), Path.Combine(roBase, "updater"))
        { TestRunningProcesses = () => [] };
        var roScanPoisoned = roEngineReload.Scan(roOpts);
        Check(roScanPoisoned.TargetConvIdsForDb.SetEquals([roChild]),
            "3.6.0 · 含 null 条目的损坏 file_parse_cache.json 不会导致扫描崩溃");
        File.SetAttributes(roHub, FileAttributes.ReadOnly);
        try
        {
            var roApply = roEngine.Apply(roScan2, roOpts);
            using var checkConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = roDb, Pooling = false }.ToString());
            checkConn.Open();
            using var checkCmd = checkConn.CreateCommand();
            checkCmd.CommandText = "SELECT count(*) FROM conversation_summaries";
            long remainingRows = Convert.ToInt64(checkCmd.ExecuteScalar());
            Check(roApply.ExitCode == 2 && roApply.OkCount == 0 && remainingRows == 2
                && !File.Exists(roEngine.MarkerPath) && HubIndex.Read(roHub).Contains(roChild)
                && File.Exists(Path.Combine(roEngine.ConvDir, roChild + ".db")),
                "只读辅助索引在文件操作前拒绝，保留原会话与两份索引，不创建中断记录");
        }
        finally
        {
            File.SetAttributes(roHub, FileAttributes.Normal);
        }

        // 3.6.0-RC2 permanent regressions: owner-chapter/record/both subtree protection (3.5.0 parity),
        // Indexed type-4 reference and legacy directory manifest guards.
        string rc2Base = Path.Combine(root, "rc2-perm");
        var rc2Engine = new CleanerEngine(Path.Combine(rc2Base, "self"), Path.Combine(rc2Base, "gemini"),
            Path.Combine(rc2Base, "appdata"), Path.Combine(rc2Base, "legacy"), Path.Combine(rc2Base, "updater"))
        { TestRunningProcesses = () => [] };
        Directory.CreateDirectory(rc2Engine.ConvDir);
        Directory.CreateDirectory(rc2Engine.BrainDir);
        Directory.CreateDirectory(rc2Engine.BrowserRecDir);
        Directory.CreateDirectory(rc2Engine.AppDataGemini);
        string rc2Db = rc2Engine.SummariesDbPath;
        string rOwner = Guid.NewGuid().ToString("D"), rChild = Guid.NewGuid().ToString("D"), rExt = Guid.NewGuid().ToString("D");
        string rTs = DateTime.UtcNow.AddDays(-20).ToString("O");
        byte[] mRO = [138, 1, 38, 50, 36, .. System.Text.Encoding.ASCII.GetBytes(rOwner)];
        byte[] mRE = [138, 1, 38, 50, 36, .. System.Text.Encoding.ASCII.GetBytes(rExt)];
        byte[] mRC = [138, 1, 76, 42, 36, .. System.Text.Encoding.ASCII.GetBytes(rOwner), 50, 36, .. System.Text.Encoding.ASCII.GetBytes(rOwner)];
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = rc2Db, Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY, parent_conversation_id TEXT,
                    nesting_depth INTEGER, agent_name TEXT, title TEXT, status TEXT, not_fully_idle INTEGER,
                    killed INTEGER, source TEXT, last_modified_time TEXT, last_user_input_time TEXT, raw_summary BLOB);
                CREATE TABLE conversations_fts(conversation_id TEXT, archived INTEGER DEFAULT 0);
                CREATE TABLE conversation_parents(conversation_id TEXT, parent_id TEXT);
                """;
            cmd.ExecuteNonQuery();
            void SeedRc2(string cid, string pid, int depth, string agent, byte[] raw)
            {
                using var ins = c.CreateCommand();
                ins.CommandText = "INSERT INTO conversation_summaries VALUES($c,$p,$d,$a,'t','CASCADE_RUN_STATUS_IDLE',0,0,'s',$t,NULL,$r); INSERT INTO conversations_fts VALUES($c,0);";
                ins.Parameters.AddWithValue("$c", cid);
                ins.Parameters.AddWithValue("$p", pid);
                ins.Parameters.AddWithValue("$d", depth);
                ins.Parameters.AddWithValue("$a", agent);
                ins.Parameters.AddWithValue("$t", rTs);
                ins.Parameters.AddWithValue("$r", raw);
                ins.ExecuteNonQuery();
                if (!string.IsNullOrEmpty(pid))
                {
                    using var pIns = c.CreateCommand();
                    pIns.CommandText = "INSERT INTO conversation_parents VALUES($c,$p)";
                    pIns.Parameters.AddWithValue("$c", cid);
                    pIns.Parameters.AddWithValue("$p", pid);
                    pIns.ExecuteNonQuery();
                }
                string cdb = Path.Combine(rc2Engine.ConvDir, cid + ".db");
                using var cc = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = cdb, Pooling = false }.ToString());
                cc.Open();
                using var ccmd = cc.CreateCommand();
                ccmd.CommandText = "CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER); CREATE TABLE parent_references(idx INTEGER, data BLOB); CREATE TABLE trajectory_metadata_blob(data BLOB); INSERT INTO trajectory_meta VALUES($c,4); INSERT INTO trajectory_metadata_blob VALUES($m);";
                ccmd.Parameters.AddWithValue("$c", cid);
                ccmd.Parameters.AddWithValue("$m", raw[3..]);
                ccmd.ExecuteNonQuery();
                File.SetLastWriteTimeUtc(cdb, DateTime.UtcNow.AddDays(-20));
            }
            SeedRc2(rOwner, "", 0, "", mRO);
            SeedRc2(rExt, "", 0, "", mRE);
            SeedRc2(rChild, rOwner, 1, "sub", mRC);
        }
        File.WriteAllBytes(Path.Combine(rc2Engine.AgyDir, "agyhub_summaries_proto.pb"),
            [.. MakeHubEntry(rOwner, mRO), .. MakeHubEntry(rExt, mRE), .. MakeHubEntry(rChild, mRC)]);

        // (1) owner-chapter / owner-record / owner-both subtree protection
        string rChapDir = Path.Combine(rc2Engine.AgyDir, "chapter_titles");
        Directory.CreateDirectory(rChapDir);
        string rChapFile = Path.Combine(rChapDir, rOwner + ".pb");
        File.WriteAllBytes(rChapFile, [1, 2, 3]);
        bool chapBlocked = !rc2Engine.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 }).TargetConvIdsForDb.Contains(rChild);
        File.Delete(rChapFile);
        string rRecDir = Path.Combine(rc2Engine.BrowserRecDir, rOwner);
        Directory.CreateDirectory(rRecDir);
        bool recBlocked = !rc2Engine.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 }).TargetConvIdsForDb.Contains(rChild);
        Directory.Delete(rRecDir);
        Check(chapBlocked && recBlocked, "3.6.0-RC2 · owner-chapter 与 owner-record 恢复整棵子树保护");

        // (2) indexed type-4 parent_references protection
        byte[] type4Ref = [10, 36, .. System.Text.Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("D")), 16, 1, 50, 36, .. System.Text.Encoding.ASCII.GetBytes(rChild)];
        using (var ec = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(rc2Engine.ConvDir, rExt + ".db"), Pooling = false }.ToString()))
        {
            ec.Open();
            using var ecmd = ec.CreateCommand();
            ecmd.CommandText = "INSERT INTO parent_references VALUES(0,$d);";
            ecmd.Parameters.AddWithValue("$d", type4Ref);
            ecmd.ExecuteNonQuery();
        }
        Check(!rc2Engine.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 }).TargetConvIdsForDb.Contains(rChild),
            "3.6.0-RC2 · 索引内 type-4 parent_references 阻断目标子会话清理");

        // (3) AutoMode blocks IncludeLegacy
        string rLeg = Path.Combine(rc2Engine.AppDataGemini, "old.tmp");
        File.WriteAllText(rLeg, "keep");
        File.SetLastWriteTimeUtc(rLeg, DateTime.UtcNow.AddDays(-20));
        Directory.SetLastWriteTimeUtc(rc2Engine.AppDataGemini, DateTime.UtcNow.AddDays(-20));
        var badAutoOpts = new CleanupOptions { AutoMode = true, IncludeLegacy = true, UseRecycleBin = false, GraceMinutes = 0 };
        var badAutoRes = rc2Engine.Apply(rc2Engine.Scan(badAutoOpts), badAutoOpts);
        Check(badAutoRes.ExitCode == 2 && File.Exists(rLeg),
            "3.6.0-RC2 · AutoMode 严禁清理 LegacyGeminiAppData");
    }
}

// A legacy summary omits raw_summary. Its synthetic conversation files still
// need an independently verifiable identity and an explicit empty reference set.
internal static class LegacyConversationFixture
{
    internal static void Create(string path, string id)
    {
        if (!Guid.TryParseExact(id, "D", out var parsed) || parsed == Guid.Empty
            || !PlatformPaths.PathComparer.Equals(Path.GetFileName(path), id + ".db"))
            throw new ArgumentException("Invalid synthetic conversation file.");
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            PRAGMA page_size=1024;
            PRAGMA journal_mode=MEMORY;
            BEGIN;
            CREATE TABLE trajectory_meta(cascade_id TEXT NOT NULL, trajectory_type INTEGER NOT NULL);
            INSERT INTO trajectory_meta VALUES($id, 4);
            CREATE TABLE parent_references(idx INTEGER, data BLOB);
            COMMIT;
            """;
        sql.Parameters.AddWithValue("$id", id);
        sql.ExecuteNonQuery();
    }
}
