using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

internal static partial class SelfTest
{
    // Some packaged hosts permit writes in TEMP but deny atomic rename. Probe
    // the operation used by the whitelist and history before creating fixtures.
    private static string CreateSelfTestDirectory(string selfDir)
    {
        var dir = Directory.CreateTempSubdirectory("ac-");
        string src = Path.Combine(dir.FullName, "probe");
        string dst = src + ".moved";
        try
        {
            File.WriteAllText(src, "test");
            File.Move(src, dst);
            File.Delete(dst);
            return dir.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(src);
            File.Delete(dst);
            dir.Delete(false);
            string fallback = Path.Combine(selfDir, "cache", $"selftest-{Guid.NewGuid():N}");
            SafeDeleter.CheckAncestors(fallback);
            if (Path.Exists(fallback)) throw new IOException("自检目录冲突");
            Directory.CreateDirectory(fallback);
            SafeDeleter.CheckAncestors(fallback);
            Console.WriteLine("[SAFETY_INFO] 系统临时目录无法完成文件重命名，改用程序缓存中的独立自检目录。");
            return fallback;
        }
    }

    internal static int Run(Func<string, string, bool> tryCreateJunction, Action<CleanerEngine>? checkUi = null)
    {
        // Run the path fence against synthetic profile paths as well.
        string userProfile = Path.Combine(AppContext.BaseDirectory, "fence-profile");
        var engine = new CleanerEngine(null, Path.Combine(userProfile, ".gemini"),
            Path.Combine(userProfile, "app"), Path.Combine(userProfile, "legacy"), Path.Combine(userProfile, "updater"));
        string[] forbidden =
        [
            Path.Combine(userProfile, "Desktop"),
            Path.Combine(userProfile, "Documents"),
            Path.Combine(userProfile, "Downloads"),
            engine.BrainDir,
            engine.ConvDir,
            engine.SummariesDbPath,
            Path.Combine(engine.GeminiDir, "config"),
            Path.Combine(engine.AgyDir, "plugin_data"),
            Path.Combine(engine.AppDataAgy, "Preferences"),
            Path.Combine(engine.AppDataAgy, "app_storage.json"),
            Path.Combine(engine.AppDataAgy, "Partitions"),
            engine.SelfDir,
            Path.Combine(engine.SelfDir, "AntigravityCleaner.exe")
        ];

        int blocked = 0;
        foreach (var p in forbidden)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            try
            {
                engine.Deleter.ValidateTarget(p);
                Console.WriteLine($"[SAFETY_FAIL] 未能阻断禁止路径: {p}");
                return 1;
            }
            catch (InvalidOperationException)
            {
                blocked++;
            }
        }
        Console.WriteLine($"[SAFETY_PASS] 路径硬围栏: {blocked}/{forbidden.Length} 个禁止路径全部阻断。");

        // 2. Isolated synthetic temp-dir safety & performance parity tests
        string? tmpRoot = null;
        var createdJunctions = new List<string>();

        try
        {
            tmpRoot = CreateSelfTestDirectory(engine.SelfDir);
            if (OperatingSystem.IsLinux()) SafeDeleter.TestTrashDirOverride = Path.Combine(tmpRoot, "Trash");
            string tmpSelf = Path.Combine(tmpRoot, "self");
            string tmpGemini = Path.Combine(tmpRoot, "gemini");
            string tmpAgy = Path.Combine(tmpGemini, "antigravity");
            string tmpConv = Path.Combine(tmpAgy, "conversations");
            string tmpBrain = Path.Combine(tmpAgy, "brain");
            string tmpAnnot = Path.Combine(tmpAgy, "annotations");
            string tmpGlobalScratch = Path.Combine(tmpAgy, "scratch");
            string tmpAppDataAgy = Path.Combine(tmpRoot, "appdata_agy");
            string tmpAppDataGemini = Path.Combine(tmpRoot, "appdata_gemini");
            string tmpUpdater = Path.Combine(tmpRoot, "updater");
            string outsideDir = Path.Combine(tmpRoot, "outside_project");

            Directory.CreateDirectory(tmpSelf);
            Directory.CreateDirectory(tmpConv);
            Directory.CreateDirectory(tmpBrain);
            Directory.CreateDirectory(tmpAnnot);
            Directory.CreateDirectory(tmpGlobalScratch);
            Directory.CreateDirectory(tmpAppDataAgy);
            Directory.CreateDirectory(tmpAppDataGemini);
            Directory.CreateDirectory(tmpUpdater);
            Directory.CreateDirectory(outsideDir);

            string preciousFile = Path.Combine(outsideDir, "precious.txt");
            File.WriteAllText(preciousFile, "DO_NOT_DELETE_SENTINEL", Encoding.UTF8);

            // (a) Corrupted conversation_summaries.db MUST set DbLoadFailed=true & schedule ZERO orphan .db deletions
            string corruptDb = Path.Combine(tmpAgy, "conversation_summaries.db");
            File.WriteAllText(corruptDb, "CORRUPTED_NON_SQLITE_HEADER_BYTES", Encoding.UTF8);

            string activeUuid = Guid.NewGuid().ToString("D");
            string activeConvDb = Path.Combine(tmpConv, $"{activeUuid}.db");
            LegacyConversationFixture.Create(activeConvDb, activeUuid);
            string activeBrainDir = Path.Combine(tmpBrain, activeUuid);
            Directory.CreateDirectory(activeBrainDir);
            File.WriteAllText(Path.Combine(activeBrainDir, "notes.md"), "important notes", Encoding.UTF8);

            var synEngine = new CleanerEngine(tmpSelf, tmpGemini, tmpAppDataAgy, tmpAppDataGemini, tmpUpdater)
            {
                TestRunningProcesses = () => []
            };
            var synScan = synEngine.Scan(new CleanupOptions { GraceMinutes = 0 });

            if (!synScan.DbLoadFailed || string.IsNullOrWhiteSpace(synScan.DbLoadError))
            {
                Console.WriteLine("[SAFETY_FAIL] 损坏的 conversation_summaries.db 未触发 DbLoadFailed=true！");
                return 1;
            }

            bool scheduledAnyConvDb = synScan.Actions.Any(a =>
                !string.IsNullOrEmpty(a.TargetPath)
                && a.TargetPath.StartsWith(tmpConv, PlatformPaths.PathComparison));
            if (scheduledAnyConvDb)
            {
                Console.WriteLine("[SAFETY_FAIL] 汇总库损坏时仍将 conversations/*.db 误判为孤儿并计划删除！");
                return 1;
            }

            if (synScan.StaleDbRows.Count > 0 || synScan.Actions.Any(a => a.Category == CleanupCategory.SqliteVacuum))
            {
                Console.WriteLine("[SAFETY_FAIL] 汇总库损坏时仍计划了 StaleDbRows 或 SqliteVacuum！");
                return 1;
            }
            Console.WriteLine($"[SAFETY_PASS] 损坏汇总库保护: DbLoadFailed=true ({synScan.DbLoadError})，0 个会话 .db 被误删，0 个 SQLite 任务。");

            RunSafetyRegressions(tmpRoot, checkUi);
            RunWorkflowRegressions(tmpRoot);
            if (OperatingSystem.IsLinux()) RunLinuxRegressions(tmpRoot);

            // (b) SafeDeleter outside-path rejection
            foreach (var bad in new[] { outsideDir, preciousFile })
            {
                try
                {
                    synEngine.Deleter.ValidateTarget(bad);
                    Console.WriteLine($"[SAFETY_FAIL] SafeDeleter 未能阻断范围外路径: {bad}");
                    return 1;
                }
                catch (InvalidOperationException) { }
            }

            // (c) SafeDeleter NTFS junction rejection & nested junction non-following (even with useRecycleBin: true)
            string directJunction = Path.Combine(tmpBrain, "junction_trap");
            bool junctionsAvailable = tryCreateJunction(directJunction, outsideDir);
            if (junctionsAvailable)
            {
                createdJunctions.Add(directJunction);

                if (!SafeDeleter.IsReparsePoint(directJunction))
                {
                    Console.WriteLine("[SAFETY_FAIL] IsReparsePoint 未能识别 NTFS 联接点！");
                    return 1;
                }

                try
                {
                    synEngine.Deleter.ValidateTarget(directJunction);
                    Console.WriteLine("[SAFETY_FAIL] ValidateTarget 未能阻断 NTFS 联接点目标！");
                    return 1;
                }
                catch (InvalidOperationException) { }

                string nestedParent = Path.Combine(tmpBrain, Guid.NewGuid().ToString("D"));
                Directory.CreateDirectory(nestedParent);
                File.WriteAllText(Path.Combine(nestedParent, "junk.txt"), "disposable", Encoding.UTF8);
                string innerJunction = Path.Combine(nestedParent, "inner_link");
                if (!tryCreateJunction(innerJunction, outsideDir))
                {
                    Console.WriteLine("[SAFETY_FAIL] 无法创建嵌套 NTFS 联接点用于自检。");
                    return 1;
                }
                createdJunctions.Add(innerJunction);

                if (!SafeDeleter.ContainsReparsePoint(nestedParent))
                {
                    Console.WriteLine("[SAFETY_FAIL] ContainsReparsePoint 未能检测到嵌套联接点！");
                    return 1;
                }

                var (delOk, delMsg) = synEngine.Deleter.DeletePath(nestedParent, useRecycleBin: true);
                if (delOk || !File.Exists(Path.Combine(nestedParent, "junk.txt")) || !Directory.Exists(innerJunction))
                {
                    Console.WriteLine($"[SAFETY_FAIL] 含内部联接点的目录应保留: {delMsg}");
                    return 1;
                }

                if (!File.Exists(preciousFile) || File.ReadAllText(preciousFile, Encoding.UTF8) != "DO_NOT_DELETE_SENTINEL")
                {
                    Console.WriteLine("[SAFETY_FAIL] 严重事故：删除含内部联接点目录时穿透影响了外部目标！");
                    return 1;
                }
                Console.WriteLine($"[SAFETY_PASS] 联接点与范围外防护: 直接联接点已阻断，嵌套联接点已保留({delMsg})且外部目标完好。");

                try
                {
                    synEngine.Deleter.ValidateTarget(Path.Combine(directJunction, "precious.txt"));
                    throw new IOException("未阻断父目录中的联接点");
                }
                catch (InvalidOperationException) { }
                Directory.Delete(innerJunction, false);
                // Remove directJunction before parity & parallel delete tests
                try { Directory.Delete(directJunction, false); } catch { }
            }
            else Console.WriteLine("[SAFETY_SKIP] 无法在临时目录创建真实 NTFS 联接点，继续其余测试。");

            // (d) Whitelist helper round-trip inside isolated temp SelfDir
            if (!synEngine.AddToKeepList(activeUuid, "selftest") || !synEngine.IsConvWhitelisted(activeUuid))
            {
                Console.WriteLine("[SAFETY_FAIL] AddToKeepList / IsConvWhitelisted 校验失败！");
                return 1;
            }
            if (!synEngine.RemoveFromKeepList(activeUuid) || synEngine.IsConvWhitelisted(activeUuid))
            {
                Console.WriteLine("[SAFETY_FAIL] RemoveFromKeepList 校验失败！");
                return 1;
            }
            string blockedSelfPath = Path.Combine(tmpRoot, "not-a-dir-sentinel.txt");
            File.WriteAllText(blockedSelfPath, "file", Encoding.UTF8);
            var blockedSelfEngine = new CleanerEngine(blockedSelfPath, tmpGemini, tmpAppDataAgy, tmpAppDataGemini, tmpUpdater);
            if (!synEngine.IsSelfDirWritable() || blockedSelfEngine.IsSelfDirWritable())
            {
                Console.WriteLine("[SAFETY_FAIL] SelfDir 可写性探针校验失败！");
                return 1;
            }
            string helpEn = CliRunner.BuildHelpText(true), helpZh = CliRunner.BuildHelpText(false);
            if (!helpEn.Contains("Usage:", StringComparison.Ordinal) || !helpZh.Contains("用法:", StringComparison.Ordinal)
                || !helpEn.Contains("--lang en|zh", StringComparison.Ordinal) || !helpZh.Contains("--lang en|zh", StringComparison.Ordinal))
            {
                Console.WriteLine("[SAFETY_FAIL] CLI 中英帮助文本校验失败！");
                return 1;
            }
            Console.WriteLine("[SAFETY_PASS] 白名单读写、目录可写探针与 CLI 双语帮助自检通过。");

            // (e) Verify SQLite read-only connection + mmap released file handle cleanly
            File.Delete(corruptDb);

            // (f) ReevaluateFromSnapshot 100% parity check against full Scan (with SIMD >64KB JSONL, descendants, pinned, scratch, whitelist)
            if (!RunSnapshotParitySelfTest(synEngine, corruptDb, tmpConv, tmpBrain, tmpAnnot, tmpGlobalScratch, activeUuid))
                return 1;

            // Verify DB lock released immediately after valid SQLite scan
            File.Delete(corruptDb);
            Console.WriteLine("[SAFETY_PASS] SQLite 只读句柄与 mmap 锁释放自检通过。");

            // (g) Parallel Permanent Delete check (24 dirs including ReadOnly files & nested NTFS junction)
            var parallelTargets = new List<string>();
            var parallelEngine = new CleanerEngine(tmpSelf, Path.Combine(tmpRoot, "parallel-gemini"),
                tmpAppDataAgy, tmpAppDataGemini, tmpUpdater)
            {
                TestRunningProcesses = () => []
            };
            for (int i = 0; i < 24; i++)
            {
                string dir = Path.Combine(parallelEngine.GlobalScratchDir, $"par_junk_{i:D2}");
                Directory.CreateDirectory(dir);
                string sub = Path.Combine(dir, "sub");
                Directory.CreateDirectory(sub);
                string roFile = Path.Combine(sub, "readonly_pack.dat");
                File.WriteAllText(roFile, $"payload-{i}", Encoding.UTF8);
                File.SetAttributes(roFile, FileAttributes.ReadOnly);

                if (i == 12 && junctionsAvailable)
                {
                    string junc = Path.Combine(dir, "nested_junc");
                    if (!tryCreateJunction(junc, outsideDir))
                    {
                        Console.WriteLine("[SAFETY_FAIL] 无法在并行删除测试目录创建嵌套联接点。");
                        return 1;
                    }
                    createdJunctions.Add(junc);
                }
                parallelTargets.Add(dir);
            }

            var parOptions = new CleanupOptions { UseRecycleBin = false, IncludeVacuum = false, CleanGlobalScratch = true };
            if (junctionsAvailable)
            {
                var rejected = parallelEngine.Apply(parallelEngine.Scan(parOptions), parOptions);
                if (rejected.ExitCode != 2 || !parallelTargets.All(Directory.Exists))
                    throw new InvalidOperationException("嵌套联接点未阻止整个删除计划");
                Directory.Delete(Path.Combine(parallelTargets[12], "nested_junc"), false);
            }
            var parScan = parallelEngine.Scan(parOptions);
            var parApply = parallelEngine.Apply(parScan, parOptions);
            if (parApply.ExitCode != 0 || parApply.FailCount != 0 || parApply.OkCount != 24
                || parApply.Verification is not { Passed: true, RemainingPaths: 0 })
                throw new InvalidOperationException($"并行永久删除计数异常 ok={parApply.OkCount}, fail={parApply.FailCount}, rc={parApply.ExitCode}");
            if (parallelTargets.Any(Directory.Exists))
            {
                Console.WriteLine("[SAFETY_FAIL] 并行永久删除后仍有目录残留！");
                return 1;
            }
            if (!File.Exists(preciousFile) || File.ReadAllText(preciousFile, Encoding.UTF8) != "DO_NOT_DELETE_SENTINEL")
            {
                Console.WriteLine("[SAFETY_FAIL] 严重事故：并行永久删除穿透影响了外部目标！");
                return 1;
            }
            Console.WriteLine($"[SAFETY_PASS] 并行永久删除自检: 24/24 目录（含只读文件）安全清空且外部目标完好。");

            if (!junctionsAvailable) return 4; // incomplete, never count as a full pass

            // (h) Batched Recycle Bin (DeletePathsRecycleBinBatch) safety & isolation check (zero real Recycle Bin litter)
            string rbDirNested1 = Path.Combine(tmpBrain, "rb_nested_junc_dir_1");
            Directory.CreateDirectory(rbDirNested1);
            File.WriteAllText(Path.Combine(rbDirNested1, "inside1.txt"), "bye1", Encoding.UTF8);
            string rbInnerJunc1 = Path.Combine(rbDirNested1, "link_out");
            if (!tryCreateJunction(rbInnerJunc1, outsideDir))
            {
                Console.WriteLine("[SAFETY_FAIL] 无法创建批量回收站测试嵌套联接点 1。");
                return 1;
            }
            createdJunctions.Add(rbInnerJunc1);

            string rbDirNested2 = Path.Combine(tmpBrain, "rb_nested_junc_dir_2");
            Directory.CreateDirectory(rbDirNested2);
            File.WriteAllText(Path.Combine(rbDirNested2, "inside2.txt"), "bye2", Encoding.UTF8);
            string rbInnerJunc2 = Path.Combine(rbDirNested2, "link_out");
            if (!tryCreateJunction(rbInnerJunc2, outsideDir))
            {
                Console.WriteLine("[SAFETY_FAIL] 无法创建批量回收站测试嵌套联接点 2。");
                return 1;
            }
            createdJunctions.Add(rbInnerJunc2);

            string rbDirectJunc = Path.Combine(tmpBrain, "rb_direct_junc");
            if (!tryCreateJunction(rbDirectJunc, outsideDir))
            {
                Console.WriteLine("[SAFETY_FAIL] 无法创建批量回收站测试直接联接点。");
                return 1;
            }
            createdJunctions.Add(rbDirectJunc);

            // 8 targets exercises the Parallel.For precheck path without dumping dummy files into the real Recycle Bin
            string[] batchInput =
            [
                Path.Combine(tmpBrain, "missing_0.tmp"),
                rbDirNested1,
                rbDirectJunc,
                preciousFile,
                Path.Combine(tmpBrain, "missing_1.tmp"),
                rbDirNested2,
                Path.Combine(tmpBrain, "missing_2.tmp"),
                Path.Combine(tmpBrain, "missing_3.tmp")
            ];
            var batchRes = synEngine.Deleter.DeletePathsRecycleBinBatch(batchInput);

            if (!batchRes[0].Ok || batchRes[0].Message != "already_missing"
                || !batchRes[4].Ok || batchRes[4].Message != "already_missing"
                || !batchRes[6].Ok || batchRes[6].Message != "already_missing"
                || !batchRes[7].Ok || batchRes[7].Message != "already_missing")
            {
                Console.WriteLine($"[SAFETY_FAIL] 批量回收站缺失项处理异常: {string.Join("; ", batchRes.Select(r => $"{r.Ok}:{r.Message}"))}");
                return 1;
            }
            if (batchRes[1].Ok || !File.Exists(Path.Combine(rbDirNested1, "inside1.txt"))
                || batchRes[5].Ok || !File.Exists(Path.Combine(rbDirNested2, "inside2.txt")))
            {
                Console.WriteLine($"[SAFETY_FAIL] 批量回收站未正确安全隔离含嵌套联接点目录: {batchRes[1].Ok}:{batchRes[1].Message} / {batchRes[5].Ok}:{batchRes[5].Message}");
                return 1;
            }
            if (batchRes[2].Ok || !Directory.Exists(rbDirectJunc)
                || batchRes[3].Ok || !File.Exists(preciousFile) || File.ReadAllText(preciousFile, Encoding.UTF8) != "DO_NOT_DELETE_SENTINEL")
            {
                Console.WriteLine("[SAFETY_FAIL] 严重事故：批量回收站未阻断直接联接点/范围外文件或损坏了外部目标！");
                return 1;
            }
            try { Directory.Delete(rbDirectJunc, false); } catch { }
            Console.WriteLine("[SAFETY_PASS] 批量回收站自检: 并行预检、直接联接点/范围外阻断、嵌套联接点保留全部通过（零回收站残留）。");

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SAFETY_FAIL] 合成环境自检异常: {ex.Message}");
            return 1;
        }
        finally
        {
            if (OperatingSystem.IsLinux()) SafeDeleter.TestTrashDirOverride = null;
            foreach (var j in createdJunctions)
            {
                try { if (Directory.Exists(j)) Directory.Delete(j, false); } catch { }
            }
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    private static bool RunSnapshotParitySelfTest(
        CleanerEngine synEngine,
        string dbPath,
        string convDir,
        string brainDir,
        string annotDir,
        string globalScratchDir,
        string activeUuid)
    {
        string pinnedArchivedUuid = Guid.NewGuid().ToString("D");
        string archivedUuid = Guid.NewGuid().ToString("D");
        string sub0Uuid = Guid.NewGuid().ToString("D");
        string sub1Uuid = Guid.NewGuid().ToString("D");
        string sub1ChildUuid = Guid.NewGuid().ToString("D");
        string sub2Uuid = Guid.NewGuid().ToString("D");
        string extSenderA = Guid.NewGuid().ToString("D");
        string extSenderB = Guid.NewGuid().ToString("D");

        // Create valid synthetic SQLite DB
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
        using (var conn = new SqliteConnection(csb.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE conversation_summaries (
                    conversation_id TEXT PRIMARY KEY,
                    parent_conversation_id TEXT,
                    nesting_depth INTEGER,
                    agent_name TEXT,
                    title TEXT,
                    status TEXT,
                    not_fully_idle INTEGER,
                    killed INTEGER,
                    source TEXT,
                    last_modified_time TEXT
                );
                CREATE TABLE conversation_parents (
                    conversation_id TEXT PRIMARY KEY,
                    parent_id TEXT
                );
                CREATE TABLE conversations_fts (
                    conversation_id TEXT,
                    archived INTEGER
                );
                """;
            cmd.ExecuteNonQuery();

            void InsertSummary(string cid, string pid, int depth, string agent, string title, int killed = 0)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO conversation_summaries
                    (conversation_id, parent_conversation_id, nesting_depth, agent_name, title, status, not_fully_idle, killed, source, last_modified_time)
                    VALUES ($c, $p, $d, $a, $t, 'CASCADE_RUN_STATUS_IDLE', 0, $k, '', '2026-01-01T00:00:00Z');
                    """;
                ins.Parameters.AddWithValue("$c", cid);
                ins.Parameters.AddWithValue("$p", pid);
                ins.Parameters.AddWithValue("$d", depth);
                ins.Parameters.AddWithValue("$a", agent);
                ins.Parameters.AddWithValue("$t", title);
                ins.Parameters.AddWithValue("$k", killed);
                ins.ExecuteNonQuery();
            }

            InsertSummary(activeUuid, "", 0, "", "Active Main");
            InsertSummary(pinnedArchivedUuid, "", 0, "", "Pinned Archived");
            InsertSummary(archivedUuid, "", 0, "", "Regular Archived");
            InsertSummary(sub0Uuid, activeUuid, 1, "worker0", "");
            InsertSummary(sub1Uuid, activeUuid, 1, "worker1", "");
            InsertSummary(sub1ChildUuid, sub1Uuid, 2, "grandchild", "");
            InsertSummary(sub2Uuid, activeUuid, 1, "worker2", "");
        }

        // Annotations
        File.WriteAllText(Path.Combine(annotDir, $"{pinnedArchivedUuid}.pbtxt"), "archived: true\npinned: true\ntitle: \"Pinned Archived\"\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(annotDir, $"{archivedUuid}.pbtxt"), "archived: true\ntitle: \"Regular Archived\"\n", Encoding.UTF8);

        // Active user scratch & global scratch
        string activeScratch = Path.Combine(brainDir, activeUuid, "scratch");
        Directory.CreateDirectory(activeScratch);
        File.WriteAllText(Path.Combine(activeScratch, "tmp.txt"), "active-scratch-bytes", Encoding.UTF8);
        File.WriteAllText(Path.Combine(globalScratchDir, "global.tmp"), "global-scratch-bytes", Encoding.UTF8);

        // Conversation .db + brain + transcripts (including a >70 KB single JSON line to verify chunk boundary & SIMD growth)
        foreach (var id in new[] { pinnedArchivedUuid, archivedUuid, sub0Uuid, sub1Uuid, sub1ChildUuid, sub2Uuid })
        {
            LegacyConversationFixture.Create(Path.Combine(convDir, $"{id}.db"), id);
            Directory.CreateDirectory(Path.Combine(brainDir, id));
        }

        static void WriteTranscript(string brainRoot, string cid, IEnumerable<string> lines)
        {
            string logDir = Path.Combine(brainRoot, cid, ".system_generated", "logs");
            Directory.CreateDirectory(logDir);
            File.WriteAllLines(Path.Combine(logDir, "transcript.jsonl"), lines, new UTF8Encoding(false));
        }

        string bigPadding = new string('X', 72000);
        // sub0: 0 reuses (pre-planner external sender + post-planner self sender must both be ignored)
        WriteTranscript(brainDir, sub0Uuid, [
            $"{{\"type\":\"SYSTEM_MESSAGE\",\"content\":\"[Message] sender={extSenderA}\"}}",
            "{\"type\":\"PLANNER_RESPONSE\",\"content\":\"first reply\"}",
            $"{{\"type\":\"SYSTEM_MESSAGE\",\"content\":\"[Message] sender={sub0Uuid}\"}}"
        ]);
        // sub1: 1 reuse (giant >72KB non-matching line + descendant sender ignored + 1 external sender counted)
        WriteTranscript(brainDir, sub1Uuid, [
            $"{{\"type\":\"TOOL_RESPONSE\",\"content\":\"{bigPadding}\"}}",
            "{\"type\":\"PLANNER_RESPONSE\",\"content\":\"reply\"}",
            $"{{\"type\":\"SYSTEM_MESSAGE\",\"content\":\"[Message] sender={sub1ChildUuid}\"}}",
            $"{{\"content\":\"[Message] sender={extSenderA}\",\"type\":\"SYSTEM_MESSAGE\"}}"
        ]);
        // sub2: 2 reuses
        WriteTranscript(brainDir, sub2Uuid, [
            "{\"type\":\"PLANNER_RESPONSE\",\"content\":\"reply\"}",
            $"{{\"type\":\"SYSTEM_MESSAGE\",\"content\":\"[Message] sender={extSenderA}\"}}",
            $"{{\"type\":\"SYSTEM_MESSAGE\",\"content\":\"[Message] sender={extSenderB}\"}}"
        ]);

        // Initial full scan populates memory snapshot
        var baseOpts = new CleanupOptions { GraceMinutes = 0 };
        _ = synEngine.Scan(baseOpts);

        // Verify parity across IdleDays 1,7,14,30 + disabled subagents + Scratch + Whitelist mutations
        var testCases = new List<(string Name, CleanupOptions Opts, Action? Before, Action? After)>
        {
            ("IdleDays=1", new CleanupOptions { GraceMinutes = 0, IdleDays = 1 }, null, null),
            ("IdleDays=7", new CleanupOptions { GraceMinutes = 0, IdleDays = 7 }, null, null),
            ("IdleDays=14", new CleanupOptions { GraceMinutes = 0, IdleDays = 14 }, null, null),
            ("IdleDays=30", new CleanupOptions { GraceMinutes = 0, IdleDays = 30 }, null, null),
            ("IncludeSubagents=false", new CleanupOptions { GraceMinutes = 0, IncludeSubagents = false }, null, null),
            ("ScratchOptIn=true", new CleanupOptions { GraceMinutes = 0, CleanActiveScratch = true, CleanGlobalScratch = true }, null, null),
            ("WhitelistAdd(sub0)", new CleanupOptions { GraceMinutes = 0 }, () => synEngine.AddToKeepList(sub0Uuid, "keep"), null),
            ("WhitelistRemove(sub0)", new CleanupOptions { GraceMinutes = 0 }, () => synEngine.RemoveFromKeepList(sub0Uuid), null)
        };

        double maxSnapMs = 0;
        foreach (var (name, tcOpts, before, after) in testCases)
        {
            before?.Invoke();
            var reeval = synEngine.ReevaluateFromSnapshot(tcOpts);
            if (reeval == null || !reeval.Timings.FromMemorySnapshot)
            {
                Console.WriteLine($"[SAFETY_FAIL] ReevaluateFromSnapshot({name}) 未命中内存快照！");
                return false;
            }
            if (reeval.ScanDurationMs > maxSnapMs) maxSnapMs = reeval.ScanDurationMs;

            // Compare against a completely fresh CleanerEngine instance doing a fresh disk Scan
            var freshEngine = new CleanerEngine(synEngine.SelfDir, synEngine.GeminiDir, synEngine.AppDataAgy, synEngine.AppDataGemini, synEngine.LocalUpdater);
            var fresh = freshEngine.Scan(tcOpts);
            if (fresh.Timings.FromMemorySnapshot)
            {
                Console.WriteLine($"[SAFETY_FAIL] Scan({name}) 错误标记了 FromMemorySnapshot=true！");
                return false;
            }

            if (!VerifyScanParity(name, reeval, fresh))
                return false;

            after?.Invoke();
        }

        Console.WriteLine($"[SAFETY_PASS] 内存快照一致性自检: {testCases.Count}/{testCases.Count} 组配置(闲置 1/7/14/30 天、停用子会话、Scratch、白名单)与全盘扫描 100% 一致 (最慢 {maxSnapMs:0.000} ms)。");
        return true;
    }

    private static bool VerifyScanParity(string label, ScanResult snap, ScanResult fresh)
    {
        static string ActionKey(CleanupAction a) => $"{a.Category}|{a.Kind}|{a.TargetPath}|{a.SizeBytes}|{a.FileCount}|{a.ConvId}";
        var snapActs = snap.Actions.Select(ActionKey).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var freshActs = fresh.Actions.Select(ActionKey).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (!snapActs.SequenceEqual(freshActs))
        {
            Console.WriteLine($"[SAFETY_FAIL] 快照一致性失败 ({label}): Actions 不一致 (snap={snapActs.Count}, fresh={freshActs.Count})！");
            return false;
        }

        static string ProtKey(ProtectedConvView p) => $"{p.FullId}|{p.Badge}|{p.SizeBytes}|{p.IsWhitelisted}";
        if (!snap.ProtectedActiveUsers.Select(ProtKey).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(fresh.ProtectedActiveUsers.Select(ProtKey).OrderBy(x => x, StringComparer.Ordinal)))
        {
            Console.WriteLine($"[SAFETY_FAIL] 快照一致性失败 ({label}): ProtectedActiveUsers 不一致！");
            return false;
        }
        if (!snap.KeptReusedSubagents.Select(ProtKey).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(fresh.KeptReusedSubagents.Select(ProtKey).OrderBy(x => x, StringComparer.Ordinal)))
        {
            Console.WriteLine($"[SAFETY_FAIL] 快照一致性失败 ({label}): KeptReusedSubagents 不一致！");
            return false;
        }
        if (!snap.TargetConvIdsForDb.SetEquals(fresh.TargetConvIdsForDb)
            || !snap.StaleDbRows.SetEquals(fresh.StaleDbRows)
            || snap.OptInActiveScratchBytes != fresh.OptInActiveScratchBytes
            || snap.OptInGlobalScratchBytes != fresh.OptInGlobalScratchBytes
            || snap.ActiveProtectedTotalBytes != fresh.ActiveProtectedTotalBytes)
        {
            Console.WriteLine($"[SAFETY_FAIL] 快照一致性失败 ({label}): 统计计数或 DB 集合不一致！");
            return false;
        }
        return true;
    }
}
