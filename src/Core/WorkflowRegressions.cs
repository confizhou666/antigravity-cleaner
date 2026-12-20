using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

internal static partial class SelfTest
{
    // Wire fixtures contain no real conversation IDs, prompts or database pages.
    private static byte[] VarUInt(uint value)
    {
        var bytes = new List<byte>();
        do
        {
            byte b = (byte)(value & 127);
            value >>= 7;
            bytes.Add(value > 0 ? (byte)(b | 128) : b);
        } while (value > 0);
        return bytes.ToArray();
    }

    private static byte[] Field(uint field, byte[] value) =>
        [.. VarUInt((field << 3) | 2), .. VarUInt((uint)value.Length), .. value];
    private static byte[] Uuid(uint field, string value) => Field(field, Encoding.ASCII.GetBytes(value));
    private static byte[] Workflow(string root, uint step, string? repeat = null) =>
        [.. Uuid(6, root), .. Field(12, [.. Field(1, [.. Uuid(1, repeat ?? root), 16, .. VarUInt(step)]), 24, 1])];

    private static void RunWorkflowRegressions(string tmpRoot)
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("工作流回归失败 " + label);
            Console.WriteLine("[SAFETY_PASS] 工作流 · " + label);
        }
        static string Id() => Guid.NewGuid().ToString("D");
        var root = Path.Combine(tmpRoot, "工作流 #1");
        var engine = new CleanerEngine(Path.Combine(root, "self"), Path.Combine(root, "gemini"),
            Path.Combine(root, "app"), Path.Combine(root, "old"), Path.Combine(root, "updates"))
        {
            TestRunningProcesses = () => []
        };
        foreach (var path in new[] { engine.SelfDir, engine.ConvDir, engine.BrainDir, engine.AnnotDir })
            Directory.CreateDirectory(path);
        string db = engine.SummariesDbPath;
        string FileOf(string id) => Path.Combine(engine.ConvDir, id + ".db");
        string Brain(string id) => Path.Combine(engine.BrainDir, id);
        string missing = Id(), live = Id();
        byte[] valid = Workflow(missing, 4);
        Check(ConversationMetadata.TryRead(Field(17, Workflow(missing, 257)), true, out var parsed)
            && parsed == new ConversationRelation(null, missing, 257), "支持多字节步骤与嵌套字段");
        Check(ConversationMetadata.TryReadArchive([.. Field(15, [32, 1]), .. Field(17, valid)], out bool flag) && flag
            && ConversationMetadata.TryReadArchive(Field(17, valid), out bool none) && !none
            && ConversationMetadata.TryReadArchive([.. Field(15, []), .. Field(17, valid)], out bool empty) && !empty
            && !ConversationMetadata.TryReadArchive(Field(15, [32, 2]), out _)
            && !ConversationMetadata.TryReadArchive(Field(15, [32, 0, 32, 1]), out _)
            && !ConversationMetadata.TryReadArchive([.. Field(15, [32, 0]), .. Field(15, [32, 1])], out _)
            && !ConversationMetadata.TryReadArchive(Field(15, [32, 0x80]), out _),
            "归档标记限定在字段 15.4，兼容空容器，拒绝重复、损坏与未知值");
        byte[][] invalid =
        [
            [], [.. valid, 0x80], [.. valid, .. Uuid(6, missing)], [.. valid, .. Uuid(5, live)],
            [.. valid, 8, 0x80, 0], [.. valid, 8, .. Enumerable.Repeat((byte)255, 10)],
            Workflow(missing, 4, live), Workflow(Guid.Empty.ToString(), 4), Workflow(missing, uint.MaxValue),
            valid[..^1], [.. valid[..^1], 2], [.. Uuid(6, missing), .. Field(12, [.. Field(1, Uuid(1, missing)), 24, 1])]
        ];
        Check(invalid.All(bytes => !ConversationMetadata.TryRead(bytes, false, out _))
            && !ConversationMetadata.TryRead([.. Field(17, valid), .. Field(17, valid)], true, out _)
            && !ConversationMetadata.TryRead(Field(1, valid), true, out _)
            && !ConversationMetadata.TryRead(new byte[ConversationMetadata.MaxBytes + 1], true, out _),
            "拒绝截断、越界、重复、冲突、缺少步骤和错误路径");

        static long Sql(string path, string sql, byte[]? blob = null)
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Pooling = false
            }.ToString());
            conn.Open();
            using var command = conn.CreateCommand();
            command.CommandText = sql;
            if (blob != null) command.Parameters.Add("@blob", SqliteType.Blob).Value = blob;
            return Convert.ToInt64(command.ExecuteScalar() ?? 0);
        }
        Sql(db, """
            CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY, parent_conversation_id TEXT,
                nesting_depth INTEGER, agent_name TEXT, title TEXT, status TEXT, not_fully_idle INTEGER,
                killed INTEGER, source TEXT, last_modified_time TEXT, last_user_input_time TEXT, raw_summary BLOB);
            CREATE TABLE conversations_fts(conversation_id TEXT, archived INTEGER);
            CREATE TABLE conversation_parents(conversation_id TEXT, parent_id TEXT);
            """);
        var old = DateTime.UtcNow.AddDays(-10);
        const string zeroInput = "0001-01-01 00:00:00+00:00";
        void Seed(string id, byte[] meta, bool primary = false, string? parent = null)
        {
            Sql(db, $"""
                INSERT INTO conversation_summaries VALUES ('{id}','{parent}',{(parent == null ? 0 : 1)},
                    '{(primary ? "" : "worker")}','','CASCADE_RUN_STATUS_IDLE',0,0,'','{old:O}','{zeroInput}',@blob);
                INSERT INTO conversations_fts VALUES ('{id}',0);
                """, Field(17, meta));
            Sql(FileOf(id), $"""
                CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER);
                INSERT INTO trajectory_meta VALUES ('{id}',4);
                CREATE TABLE parent_references(idx INTEGER, data BLOB);
                CREATE TABLE trajectory_metadata_blob(data BLOB);
                INSERT INTO trajectory_metadata_blob VALUES (@blob);
                """, meta);
            File.SetLastWriteTimeUtc(FileOf(id), old);
        }
        void Update(string id, byte[] meta)
        {
            Sql(db, $"UPDATE conversation_summaries SET raw_summary=@blob WHERE conversation_id='{id}'", Field(17, meta));
            Sql(FileOf(id), "UPDATE trajectory_metadata_blob SET data=@blob", meta);
            File.SetLastWriteTimeUtc(FileOf(id), old);
        }

        Seed(live, Uuid(6, live), primary: true);
        string ordinary = Id();
        Seed(ordinary, [.. Uuid(5, live), .. Uuid(6, live)], parent: live);
        File.WriteAllBytes(FileOf(ordinary) + "-shm", new byte[32768]);
        File.WriteAllBytes(FileOf(ordinary) + "-wal", []);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        ScanResult Scan() => engine.ScanColdForBenchmark(opts);
        string hub = Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb");
        byte[] HubRow(string id, byte[] metadata) => Field(1, [.. Uuid(1, id), .. Field(2, Field(17, metadata))]);
        Check(Scan().TargetConvIdsForDb.Count == 0, "现代库缺少辅助索引时保留在册分支");
        File.WriteAllBytes(hub, [.. HubRow(live, Uuid(6, live)), .. HubRow(ordinary, [.. Uuid(5, live), .. Uuid(6, live)])]);
        Check(Scan().TargetConvIdsForDb.SetEquals([ordinary]), "普通子会话的零输入时间、空 WAL 和共享内存刷新不重置计时");
        Sql(db, "DELETE FROM conversations_fts");
        byte[] Archived(byte[] meta) => [.. Field(15, [32, 1]), .. Field(17, meta)];
        Sql(db, $"UPDATE conversation_summaries SET raw_summary=@blob WHERE conversation_id='{live}'", Archived(Uuid(6,live)));
        Check(Scan().TargetConvIdsForDb.Count == 0, "仅主摘要归档且无搜索行时保护子树");
        Sql(db, $"UPDATE conversation_summaries SET raw_summary=@blob WHERE conversation_id='{live}'", Field(17, Uuid(6,live)));
        byte[] normal = [.. Uuid(5, live), .. Uuid(6, live)];
        Sql(db, $"UPDATE conversation_summaries SET raw_summary=@blob WHERE conversation_id='{ordinary}'", Archived(normal));
        Check(Scan().TargetConvIdsForDb.Count == 0, "仅子摘要归档且无标注文件时保留");
        Sql(db, $"UPDATE conversation_summaries SET raw_summary=@blob WHERE conversation_id='{ordinary}'", Field(17, normal));
        Sql(db, $"INSERT INTO conversations_fts VALUES ('{live}',0), ('{ordinary}',0)");
        Check(Scan().TargetConvIdsForDb.SetEquals([ordinary]), "解除归档后仍按原闲置规则核对");
        Sql(db, $"UPDATE conversation_summaries SET last_user_input_time='broken' WHERE conversation_id='{ordinary}'");
        Check(Scan().TargetConvIdsForDb.Count == 0, "损坏的用户输入时间不放行");
        Sql(db, $"UPDATE conversation_summaries SET last_user_input_time='{zeroInput}' WHERE conversation_id='{ordinary}'");
        File.WriteAllBytes(FileOf(ordinary) + "-wal", [1]);
        File.SetLastWriteTimeUtc(FileOf(ordinary) + "-wal", old);
        Check(Scan().TargetConvIdsForDb.Count == 0, "未合并的 WAL 即便很旧也阻止清理");
        File.Delete(FileOf(ordinary) + "-wal");
        File.SetLastWriteTimeUtc(FileOf(ordinary), DateTime.UtcNow);
        Check(Scan().TargetConvIdsForDb.Count == 0, "会话库实际写入会重置计时");

        // A committed archive update exists only in a live WAL. A private
        // copy must see it, and must not build a shared-memory file at source.
        var walRoot = Path.Combine(tmpRoot, "WAL #2");
        var walEngine = new CleanerEngine(Path.Combine(walRoot,"self"), Path.Combine(walRoot,"profile"),
            Path.Combine(walRoot,"app"), Path.Combine(walRoot,"old"), Path.Combine(walRoot,"updater"))
            { TestRunningProcesses = () => [] };
        Directory.CreateDirectory(walEngine.ConvDir);
        Directory.CreateDirectory(walEngine.SelfDir);
        string copied = walEngine.SummariesDbPath;
        using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            writer.Open();
            using var cmd = writer.CreateCommand();
            cmd.CommandText = $"PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE conversations_fts SET archived=1 WHERE conversation_id='{live}'";
            cmd.ExecuteNonQuery();
            File.Copy(db, copied);
            File.Copy(db + "-wal", copied + "-wal");
            foreach (string id in new[] { live, ordinary })
                File.Copy(FileOf(id), Path.Combine(walEngine.ConvDir, id + ".db"));
        }
        var rawWal = File.ReadAllBytes(copied + "-wal");
        var online = walEngine.ObserveOnly();
        Check(online.UsedIndexSnapshot && !online.DbLoadFailed && online.ProtectedActiveUsers.Any(x => x.Badge == "已归档")
            && !File.Exists(copied + "-shm") && File.ReadAllBytes(copied + "-wal").SequenceEqual(rawWal),
            "在线观测读取仅在 WAL 中的归档标记，原件无共享内存写入");
        string audit = System.Text.Json.JsonSerializer.Serialize(StorageAudit.Reconcile(walEngine.AgyDir, true, null));
        Check(audit.Contains("snapshot_checked") && audit.Contains("sqlite_snapshot"), "审计区分已核对的 WAL 副本与离线原库");
        File.WriteAllBytes(copied + "-wal", rawWal[..^1]);
        Check(walEngine.Scan(opts).DbLoadFailed, "截断 WAL 不得回退到过期主库");
        rawWal[^1] ^= 1;
        File.WriteAllBytes(copied + "-wal", rawWal);
        Check(walEngine.Scan(opts).DbLoadFailed && !File.Exists(copied + "-shm"), "同长 WAL 校验失败仍保留会话");
        rawWal[^1] ^= 1;
        File.WriteAllBytes(copied + "-wal", rawWal);
        Check(!walEngine.ObserveOnly().DbLoadFailed, "WAL 恢复后可以重新核实");
        Sql(db, "UPDATE conversations_fts SET archived=0");
        using (var reset = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            reset.Open();
            using var cmd = reset.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=DELETE";
            cmd.ExecuteNonQuery();
        }

        string[] gone = Enumerable.Range(0, 5).Select(_ => Id()).ToArray();
        string[] kept = Enumerable.Range(0, 51).Select(_ => Id()).ToArray();
        foreach (string id in gone)
        {
            Seed(id, valid);
            File.WriteAllBytes(FileOf(id) + "-shm", new byte[32768]);
            File.WriteAllBytes(FileOf(id) + "-wal", []);
            Directory.CreateDirectory(Path.Combine(Brain(id), ".user_uploaded"));
            string sys = Directory.CreateDirectory(Path.Combine(Brain(id), ".system_generated")).FullName;
            for (int n = 0; n < 5; n++) File.WriteAllText(Path.Combine(sys, n + ".log"), "test");
        }
        for (int n = 0; n < kept.Length; n++)
        {
            Seed(kept[n], Workflow(live, n < 16 ? 1u : n < 17 ? 2u : n < 22 ? 3u : 4u));
            File.SetLastWriteTimeUtc(FileOf(kept[n]), DateTime.UtcNow.AddDays(-2));
        }
        byte[] retained = [.. HubRow(live, Uuid(6, live)), .. Field(2, [.. Uuid(1, Id()), 16, 1])];
        retained = [.. retained, .. HubRow(ordinary, normal),
            .. kept.SelectMany((id,n) => HubRow(id, Workflow(live, n < 16 ? 1u : n < 17 ? 2u : n < 22 ? 3u : 4u)))];
        byte[] orphanRows = gone.SelectMany(id => HubRow(id, valid)).ToArray();
        byte[] malformedHub = [.. retained, .. orphanRows, 10, 0x80];
        File.WriteAllBytes(hub, malformedHub);
        Check(Scan().DbLoadFailed && Scan().TargetConvIdsForDb.Count == 0, "截断的辅助索引会锁定会话清理");
        File.WriteAllBytes(hub, [.. retained, .. orphanRows, .. HubRow(missing, Uuid(6, missing))]);
        Check(Scan().MissingRoots.Count == 0, "辅助索引仍有主键时保留");
        File.WriteAllBytes(hub, [.. retained, .. orphanRows]);
        Check(engine.Scan(opts).MissingRoots.Single().Observation == "unknown", "初次看到历史缺失不声称已观察到删除");
        Seed(missing, Uuid(6,missing), primary: true);
        File.WriteAllBytes(hub, [.. retained, .. orphanRows, .. HubRow(missing, Uuid(6, missing))]);
        Check(engine.Scan(opts).MissingRoots.Count == 0, "记录在册根与关联子会话");
        void RemoveTestRoot()
        {
            Sql(db, $"DELETE FROM conversation_summaries WHERE conversation_id='{missing}'; DELETE FROM conversations_fts WHERE conversation_id='{missing}'");
            File.Delete(FileOf(missing));
            File.WriteAllBytes(hub, [.. retained, .. orphanRows]);
        }
        using var observer = new IndexObserver(engine.AgyDir);
        RemoveTestRoot();
        Check(SpinWait.SpinUntil(() => observer.Pending, 3000) && !observer.Failed
            && observer.Take(Environment.TickCount64 + 20000) && !observer.Take(Environment.TickCount64 + 20000),
            "索引变更触发真实文件通知，短时间重复通知仅合并为一次观测");
        long tick = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        engine.TestHistoryTime = () => tick;
        var changedRoot = engine.ObserveOnly();
        Check(changedRoot.Actions.Count == 0 && gone.All(id => File.Exists(FileOf(id))),
            "变化观测不生成执行清单也不修改原文件");
        Check(changedRoot.MissingRoots.Single().Observation == "disappeared"
            && changedRoot.TargetConvIdsForDb.Count == 0, "捕获在册到缺失的变化，未授权时仅提示");
        string history = Directory.GetFiles(Path.Combine(engine.SelfDir,"cache"),"root-history-*.json").Single();
        Check(!File.ReadAllText(history).Contains(missing) && !File.ReadAllText(history).Contains(gone[0]),
            "历史文件不保存原始主或子 ID");
        string firstObservation = File.ReadAllText(history);
        tick += 86399;
        Check(engine.ObserveOnly().MissingRoots.Single() is { MissingSamples: 1, ReviewState: "uncertain" },
            "同日反复扫描不累计次数");
        string beforePreview = File.ReadAllText(history);
        tick += 1;
        Check(engine.ReevaluateFromSnapshot(new CleanupOptions { GraceMinutes = 0, IncludeCaches = false,
            IncludeUpdater = false })!.MissingRoots.Single().MissingSamples == 1
            && Scan().MissingRoots.Single().MissingSamples == 1 && File.ReadAllText(history) == beforePreview,
            "旧快照和只读预览跨天不升级观测状态");
        var restarted = new CleanerEngine(Path.Combine(root, "self"), Path.Combine(root, "gemini"),
            Path.Combine(root, "app"), Path.Combine(root, "old"), Path.Combine(root, "updates"))
            { TestRunningProcesses = () => [], TestHistoryTime = () => tick };
        var repeated = restarted.Scan(new CleanupOptions { AutoMode = true, GraceMinutes = 0 });
        Check(repeated.MissingRoots.Single() is { Observation: "absent-again", MissingSamples: 2, ReviewState: "review" }
            && repeated.TargetConvIdsForDb.Count == 0, "重启后间隔一天复查仍缺失也不会产生删除授权");
        tick += 31 * 86400;
        var longAbsent = restarted.ObserveOnly();
        Check(longAbsent.MissingRoots.Single().MissingSamples == 3 && !longAbsent.Actions.Any(),
            "跨 31 天只累计实际取样，不补记漏采日期，也不生成清理动作");
        var recheckOptions = new CleanupOptions { GraceMinutes = 0 };
        recheckOptions.ConfirmedDeletedRoots.Add(missing);
        var beforeReturn = engine.Scan(recheckOptions);
        tick += 1;
        Seed(missing, Uuid(6,missing), primary: true);
        File.WriteAllBytes(hub, [.. retained, .. orphanRows, .. HubRow(missing, Uuid(6, missing))]);
        restarted.ObserveOnly();
        RemoveTestRoot();
        var afterReturn = restarted.Scan(recheckOptions);
        Check(MissingRoot.SameConfirmedGroups(beforeReturn, afterReturn, recheckOptions.ConfirmedDeletedRoots)
            && CleanerEngine.MatchesPreview(beforeReturn, afterReturn, recheckOptions, false)
            && afterReturn.MissingRoots.Single().MissingSamples == 1,
            "分组和当前索引不变时，观测记录更新不影响本次确认");
        tick--;
        var partial = System.Text.Json.Nodes.JsonNode.Parse(firstObservation)!.AsObject();
        partial.Remove(partial.First(x => x.Value!["Samples"]!.GetValue<int>() == 1).Key);
        File.WriteAllText(history, partial.ToJsonString());
        Check(Scan().MissingRoots.Single().Observation == "unknown", "一个成员没有在册记录时全组不升级");
        File.WriteAllText(history, firstObservation);
        tick -= 32 * 86400 + 30;
        Check(Scan().MissingRoots.Single().Observation == "unknown", "时钟倒退不复用未来记录");
        tick += 31;
        Update(gone[0], Workflow(missing, 6));
        File.WriteAllBytes(hub, [.. retained, .. HubRow(gone[0], Workflow(missing,6)),
            .. gone.Skip(1).SelectMany(id => HubRow(id,valid))]);
        Check(engine.ObserveOnly().MissingRoots.Single().Observation == "unknown", "步骤变化使整组历史失效");
        Update(gone[0],valid);
        Seed(missing, Uuid(6,missing), primary: true);
        File.WriteAllBytes(hub, [.. retained, .. orphanRows, .. HubRow(missing, Uuid(6, missing))]);
        Check(engine.Scan(opts).MissingRoots.Count == 0, "主对话重新出现后撤销缺失状态");
        RemoveTestRoot();
        Check(engine.Scan(opts).MissingRoots.Single().Observation == "disappeared", "再次消失重新计时");
        File.WriteAllText(history, "{");
        Check(engine.Scan(opts).HistoryUnavailable && Scan().TargetConvIdsForDb.Count == 0,
            "观测记录损坏时近期分组仍需手动勾选");
        File.Delete(history);
        File.Delete(hub);
        opts.ConfirmedDeletedRoots.Add(missing);
        Check(Scan().MissingRoots.Count == 0 && Scan().TargetConvIdsForDb.Count == 0, "现代会话缺少辅助索引时本轮确认也不能放行");
        File.WriteAllBytes(hub, Field(2, [.. Uuid(1, Id()), 16, 1]));
        Check(Scan().MissingRoots.Count == 0, "仅标记的辅助索引不能证明主对话缺失");
        opts.ConfirmedDeletedRoots.Clear();
        File.WriteAllBytes(hub, [.. retained, .. orphanRows]);
        var initial = Scan();
        Check(initial.Workflows is { Verified: 56, Unverified: 0, PendingConfirmation: 5, Selected: 0 }
            && initial.MissingRoots.Single() is { Children: 5, WorkflowSteps: [4] } group
            && group.RootId == missing && group.Bytes == initial.Workflows.PendingBytes
            && initial.TargetConvIdsForDb.Count == 0, "56 个双源命中，5 个待确认，51 个在保留期内");
        opts.ConfirmedDeletedRoots.Add(missing);
        opts.AutoMode = true;
        Check(Scan().TargetConvIdsForDb.Count == 0, "自动巡检不继承手动删除确认");
        opts.IdleDays = 1;
        var fast = engine.ReevaluateFromSnapshot(opts);
        Check(fast != null && fast.TargetConvIdsForDb.SetEquals(kept)
            && fast.TargetConvIdsForDb.SetEquals(Scan().TargetConvIdsForDb),
            "闲置门槛改为一天时仅匹配 51 个已到期的在册分支，内存重算与全扫一致");
        opts.IdleDays = 7;
        opts.AutoMode = false;
        opts.IncludeVacuum = false;
        Check(Scan().TargetConvIdsForDb.Count == 0, "关闭索引维护后不清理会话");
        opts.IncludeVacuum = true;
        opts.IncludeDeletedTrees = false;
        Check(Scan().TargetConvIdsForDb.Count == 0, "未选择删除分支时不执行");
        opts.IncludeDeletedTrees = true;
        Check(engine.AddToKeepList(missing) && Scan().TargetConvIdsForDb.Count == 0
            && engine.RemoveFromKeepList(missing), "缺失主对话的白名单保护全部工作流");
        string first = gone[0];
        bool Excluded() => !Scan().TargetConvIdsForDb.Contains(first);
        string unknown = FileOf(first) + ".unexpected";
        File.WriteAllBytes(unknown, [0]);
        Check(Excluded(), "未知附属文件保护整个会话");
        File.Delete(unknown);
        string tree = Path.Combine(engine.WorktreesDir, first);
        Directory.CreateDirectory(Path.Combine(tree, "empty"));
        Check(Excluded(), "仅含空子目录的工作树也保留");
        Directory.Delete(Path.Combine(tree, "empty"));
        Directory.Delete(tree);
        Sql(db, $"UPDATE conversation_summaries SET not_fully_idle=NULL WHERE conversation_id='{first}'");
        Check(Excluded(), "未知空闲状态不能判定已完成");
        Sql(db, $"UPDATE conversation_summaries SET not_fully_idle=0 WHERE conversation_id='{first}'");
        string upload = Path.Combine(Brain(first), ".user_uploaded", "project.txt");
        File.WriteAllText(upload, "keep");
        Check(Excluded(), "上传目录一旦有文件即保护");
        File.Delete(upload);
        string scratch = Path.Combine(Brain(first), "scratch");
        Directory.CreateDirectory(scratch);
        File.WriteAllText(Path.Combine(scratch, "draft"), "keep");
        Check(Excluded(), "保护 Scratch 草稿");
        File.Delete(Path.Combine(scratch, "draft"));
        Directory.Delete(scratch);
        Sql(db, $"UPDATE conversations_fts SET archived=1 WHERE conversation_id='{first}'");
        Check(Excluded(), "保护已归档工作流");
        Sql(db, $"UPDATE conversations_fts SET archived=0 WHERE conversation_id='{first}'");
        Sql(db, $"INSERT INTO conversation_parents VALUES ('{first}','{live}')");
        Check(Excluded(), "显式父级与工作流冲突时不清理");
        Sql(db, "DELETE FROM conversation_parents");
        Sql(FileOf(first), "UPDATE trajectory_metadata_blob SET data=@blob", Workflow(missing, 6));
        Check(Scan().Workflows.Unverified == 1 && Excluded(), "同一主对话但步骤冲突时保护");
        Update(first, valid);
        Sql(FileOf(first), $"UPDATE trajectory_meta SET cascade_id='{live}'");
        Check(Excluded(), "数据库身份与文件名不一致时保护");
        Sql(FileOf(first), $"UPDATE trajectory_meta SET cascade_id='{first}'");
        Sql(db, $"UPDATE conversation_summaries SET raw_summary=@blob WHERE conversation_id='{first}'", valid);
        Check(Excluded(), "损坏的摘要不能凭名称推断归属");
        Update(first, valid);
        File.WriteAllBytes(FileOf(missing) + "-shm", []);
        Check(Scan().TargetConvIdsForDb.Count == 0, "主对话仅剩附属文件时暂停整组");
        File.Delete(FileOf(missing) + "-shm");

        Sql(db, $"INSERT INTO conversations_fts VALUES ('{missing}',0)");
        Check(Scan().MissingRoots.Count == 0 && Excluded(), "仅搜索索引出现主对话也暂停整组");
        Sql(db, $"DELETE FROM conversations_fts WHERE conversation_id='{missing}'");
        string detached = Id();
        byte[] referenceMeta = [.. Uuid(1, Id()), 16, 1, .. Uuid(6, missing)];
        Sql(FileOf(detached), $"""
            CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER);
            INSERT INTO trajectory_meta VALUES ('{detached}',22);
            CREATE TABLE parent_references(data BLOB);
            INSERT INTO parent_references VALUES (@blob);
            """, referenceMeta);
        Check(ReferenceAudit.TryRead(engine.ConvDir, detached) is [var refId] && refId == missing
            && Scan().MissingRoots.Count == 0 && Excluded(), "无摘要的类型 22 引用阻止将仍被引用的主对话判成缺失");
        File.WriteAllBytes(FileOf(detached) + "-wal", [1,2,3]);
        Check(Scan().DbLoadFailed && Scan().TargetConvIdsForDb.Count == 0, "无摘要库有未合并写入时暂停会话清理");
        File.Delete(FileOf(detached) + "-wal");
        Sql(FileOf(detached), "UPDATE parent_references SET data=@blob", [.. referenceMeta, .. Uuid(6, live)]);
        Check(ReferenceAudit.TryRead(engine.ConvDir, detached) == null && Scan().DbLoadFailed && Scan().TargetConvIdsForDb.Count == 0,
            "类型 22 引用冲突不会产生清理授权");
        Sql(FileOf(detached), "DELETE FROM parent_references");
        Check(!Scan().DbLoadFailed && Scan().TargetConvIdsForDb.SetEquals(gone),
            "核实为空的外部引用表不锁定无关分支");
        File.Delete(FileOf(detached));
        var preview = Scan();
        Check(preview.MissingRoots.Single().ReviewState == "confirmed" &&
            engine.ObserveOnly().MissingRoots.Single().ReviewState != "confirmed", "核实状态仅在当前授权清单可见");
        Check(preview.TargetConvIdsForDb.SetEquals(gone) && preview.Workflows.Selected == 5
            && preview.Actions.Where(a => a.ConvId != null).Sum(a => a.FileCount) == 40
            && preview.Actions.Where(a => a.ConvId != null).Sum(a => a.SizeBytes) == preview.MissingRoots.Single().Bytes,
            "只选已确认的 5 个会话，覆盖 40 个文件且字节数一致");
        Check(MissingRoot.SameConfirmedGroups(preview, Scan(), opts.ConfirmedDeletedRoots), "相同分组可以保留本轮确认");
        Update(first, Workflow(missing, 5));
        File.WriteAllBytes(hub, [.. retained, .. HubRow(first, Workflow(missing,5)),
            .. gone.Skip(1).SelectMany(id => HubRow(id,valid))]);
        Check(!MissingRoot.SameConfirmedGroups(preview, Scan(), opts.ConfirmedDeletedRoots),
            "成员数不变但工作流步骤改变时撤销本轮确认");
        Check(engine.Apply(preview, opts).ExitCode == 2 && File.Exists(FileOf(first)),
            "工作流步骤变化使旧预览失效");
        Update(first, valid);
        File.WriteAllBytes(hub, [.. retained, .. orphanRows]);
        bool changed = false;
        var interrupted = engine.Apply(Scan(), opts, onProgress: (_,_,message) =>
        {
            if (message == "汇总库备份完成") engine.TestClientStarted = () => true;
        });
        engine.TestClientStarted = null;
        Check(interrupted.ExitCode == 2 && gone.All(id => File.Exists(FileOf(id))),
            "备份后启动客户端，任何文件操作前中止");
        Directory.CreateDirectory(engine.AppDataAgy);
        string lockFile = Path.Combine(engine.AppDataAgy,"lockfile");
        using (var held = new FileStream(lockFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            Check(Scan().IsAntigravityRunning && engine.Apply(Scan(),opts).ExitCode == 2,
                "进程不可见但客户端锁被占用时仍禁止离线操作");
        File.Delete(lockFile);
        string member = Path.Combine(Brain(first),".system_generated","1.log");
        using (var held = new FileStream(member, FileMode.Open, FileAccess.Read, FileShare.Read))
            Check(engine.Apply(Scan(),opts).ExitCode == 2 && gone.All(id => File.Exists(FileOf(id))),
                "工作区内单文件被占用时整个清单不执行");
        var delayed = engine.Apply(Scan(), opts, onProgress: (_, _, message) =>
        {
            if (message != "汇总库备份完成") return;
            changed = true;
            File.WriteAllText(upload, "arrived");
        });
        Check(changed && delayed.ExitCode == 2 && gone.All(id => File.Exists(FileOf(id)))
            && File.ReadAllText(upload) == "arrived", "备份期间新增用户文件会中止整批删除");
        File.Delete(upload);
        // Stabilize the synthetic directory after the change injection. Keep
        // the production guard sensitive to even sub-second timestamp changes.
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(upload)!, old);
        Directory.SetLastWriteTimeUtc(Brain(first), old);
        File.WriteAllBytes(hub, [.. retained, .. orphanRows]);
        preview = Scan();
        opts.OnlyIds.UnionWith(gone.Skip(1));
        Check(engine.Apply(preview,opts).ExitCode == 2 && gone.All(id => File.Exists(FileOf(id))),
            "少指定一个子 ID，整批中止");
        opts.OnlyIds.Add(first);
        Check(CleanerEngine.ExactScope(preview,opts), "指定的 5 个 ID 与清单完全相同");
        File.WriteAllBytes(db + "-wal", [1, 2, 3, 4]);
        Check(engine.Apply(preview,opts).ExitCode == 2 && gone.All(id => File.Exists(FileOf(id)))
            && File.ReadAllBytes(db + "-wal").Length == 4, "预览后原库 WAL 损坏，执行前中止且不修改原库");
        File.Delete(db + "-wal");
        File.WriteAllBytes(hub, [.. retained, .. orphanRows, .. HubRow(Id(), Uuid(6,live))]);
        Check(engine.Apply(preview,opts).ExitCode == 2 && gone.All(id => File.Exists(FileOf(id))),
            "预览后辅助索引发生变化，停止执行");
        File.WriteAllBytes(hub, [.. retained, .. orphanRows]);
        preview = Scan();
        var ok = engine.Apply(preview, opts);
        Check(ok.ExitCode == 0 && ok.Verification is { Passed: true, RemainingIds: 0, RemainingPaths: 0, TargetIds: 5 }
            && gone.All(id => !File.Exists(FileOf(id)) && !Directory.Exists(Brain(id)))
            && kept.All(id => File.Exists(FileOf(id))) && File.Exists(FileOf(live)) && File.Exists(FileOf(ordinary))
            && Sql(db, "SELECT count(*) FROM conversation_summaries") == 53
            && Sql(db, "SELECT count(*) FROM conversations_fts") == 53
            && Sql(ok.BackupPath!, "SELECT count(*) FROM conversation_summaries") == 58,
            "隔离删除 5 个并自动复扫，51 个工作流、普通子会话与主对话全部保留");
        Check(File.ReadAllBytes(hub).SequenceEqual(retained) && File.Exists(ok.BackupPath + ".hub.pb")
            && !File.Exists(engine.MarkerPath), "仅移除目标 map 项，其余字节不变，保留辅助备份");
        Check(engine.VerifyIds(gone.ToHashSet()).Passed, "重启后可按 ID 独立复验");
        var titles = Directory.CreateDirectory(Path.Combine(engine.AgyDir, "chapter_titles"));
        string chapter = Path.Combine(titles.FullName, first + ".pb");
        File.WriteAllBytes(chapter, [1]);
        Check(!engine.VerifyIds(gone.ToHashSet()).Passed && File.Exists(chapter), "识别重建的章节缓存且不二次删除");
        File.Delete(chapter);
        File.WriteAllBytes(hub, [.. retained, .. HubRow(first,valid)]);
        Check(engine.VerifyCleanup(preview,opts,false,_ => { }).RemainingIds == 1,
            "复扫独立发现仅在辅助索引重建的条目");
        File.Delete(hub);
        Check(engine.VerifyIds(gone.ToHashSet()) is { Passed: false, RemainingIds: null, Error: not null },
            "复验时辅助索引丢失不能报告零残留");
        opts.OnlyIds.Clear();
        File.WriteAllBytes(FileOf(first) + "-journal", [1]);
        var reappeared = engine.VerifyCleanup(preview, opts, false, _ => { });
        Check(!reappeared.Passed && reappeared.RemainingPaths == 1 && File.Exists(FileOf(first) + "-journal"),
            "复扫能捕捉预览时不存在的新附属文件，且不二次删除");
        File.Delete(FileOf(first) + "-journal");
        Update(kept[0], Workflow(first, 8));
        var reference = engine.VerifyCleanup(preview, opts, false, _ => { });
        Check(!reference.Passed && reference.RemainingIds == 1, "复扫检测仅存在于元数据中的新引用");

        // Simulate a second writer just before the final write transaction.
        string victim = kept[1];
        File.SetLastWriteTimeUtc(FileOf(victim), old);
        Check(!Scan().TargetConvIdsForDb.Contains(victim), "辅助索引缺失时不列入到期工作流");
        Update(kept[0], Workflow(live, 1));
        File.SetLastWriteTimeUtc(FileOf(kept[0]), DateTime.UtcNow.AddDays(-2));
        File.WriteAllBytes(hub, retained);
        var late = Scan();
        Check(late.TargetConvIdsForDb.SetEquals([victim]), "保留期已满的工作流可单独处理");
        File.Delete(hub);
        Check(engine.Apply(late, opts).ExitCode == 2 && File.Exists(FileOf(victim)) && !File.Exists(engine.MarkerPath),
            "预览后辅助索引丢失，执行前中止并保留文件");
        File.WriteAllBytes(hub, retained);

        // Verify backup rotation prunes old .db + paired .hub.pb + orphan .hub.pb (keeps latest 3)
        string bdir = Path.Combine(engine.SelfDir, "backups");
        Directory.CreateDirectory(bdir);
        for (int b = 1; b <= 4; b++)
        {
            string bDb = Path.Combine(bdir, $"conversation_summaries_2025010{b}_000000.db");
            File.WriteAllText(bDb, "old");
            File.WriteAllText(bDb + ".hub.pb", "oldhub");
            var bTime = DateTime.UtcNow.AddDays(-20 - b);
            File.SetLastWriteTimeUtc(bDb, bTime);
            File.SetLastWriteTimeUtc(bDb + ".hub.pb", bTime);
        }
        string personal = Path.Combine(bdir, "conversation_summaries_manual.db.hub.pb");
        File.WriteAllText(personal, "keep");
        string orphanHubBak = Path.Combine(bdir, "conversation_summaries_20240101_000000.db.hub.pb");
        File.WriteAllText(orphanHubBak, "orphan");

        bool injected = false;
        var conflict = engine.Apply(late, opts, onProgress: (_, _, message) =>
        {
            if (!message.StartsWith("正在清理 SQLite", StringComparison.Ordinal)) return;
            injected = true;
            Update(kept[2], Workflow(victim, 9));
        });
        Check(injected && conflict.ExitCode == 1 && conflict.Verification is { Passed: false, RemainingIds: 1 }
            && Sql(db, $"SELECT count(*) FROM conversation_summaries WHERE conversation_id='{victim}'") == 1
            && Sql(db, $"SELECT count(*) FROM conversations_fts WHERE conversation_id='{victim}'") == 1
            && !File.Exists(FileOf(victim)) && File.Exists(engine.MarkerPath)
            && File.ReadAllBytes(hub).SequenceEqual(retained)
            && File.Exists(FileOf(kept[2])), "写入事务前新出现工作流引用时保留索引并报告残留");
        Check(Directory.GetFiles(bdir, "conversation_summaries_*.db").Length == 3
            && !File.Exists(orphanHubBak)
            && Directory.GetFiles(bdir, "conversation_summaries_*.db.hub.pb").All(p => p == personal || File.Exists(p[..^7])),
            "备份轮转同步清理旧 .db、配套 .hub.pb 及孤儿 .hub.pb");
        Check(File.Exists(personal), "保留不符合自动备份命名的手动存档");
    }
}
