using System.IO;
using static AntigravityCleaner.FaultSuite.FaultHelpers;
using static AntigravityCleaner.FaultSuite.FaultRunner;

namespace AntigravityCleaner.FaultSuite;

internal static class Rc4SafetyTests
{
    public static void RunAll(FaultRunner runner, string root)
    {
        foreach (bool recycle in new[] { false, true })
        foreach (string scenario in new[]
        {
            "Order", "Reverse", "LeafPin", "LeafArchive", "LeafRunning", "LeafWork", "LeafWhitelist",
            "RootGone", "RootUnknown", "TargetUnknown", "Conflict", "LateForeignKey",
            "ForeignRestrict", "ForeignCascade", "ForeignSetNull", "ForeignComposite", "UnrelatedTable"
        })
        {
            string key = "RC4_" + scenario + (recycle ? "_Recycle" : "_Permanent");
            runner.RunCase(root, key, path => Exercise(path, scenario, recycle));
        }
        runner.RunCase(root, "RC4_SchedulerRootGone", path => Exercise(path, "Scheduler", true));
    }

    // Explicit long-running matrix. The normal suite tests the same late mutation
    // on a very small tree. Here both timing and the number of reference sources vary.
    public static void RunScale(FaultRunner runner, string root)
    {
        foreach (int count in new[] { 255, 256, 257, 1000 })
        foreach (bool recycle in new[] { false, true })
            runner.RunCase(root, $"RC4_EarlyReference_{recycle}_{count}", path =>
                Exercise(path, "EarlyReference", recycle, dbCount: count));
    }

    private static void Exercise(string path, string scenario, bool recycle, int dbCount = 0)
    {
        var e = CreateIsolatedEngine(path);
        var ids = Enumerable.Range(0, 4).Select(_ => NewId()).Order(StringComparer.Ordinal).ToArray();
        var first = ids[0];
        bool reverse = scenario == "Reverse";
        var parent = ids[reverse ? 3 : 1];
        var middle = ids[2];
        var leaf = ids[reverse ? 1 : 3];
        var owner = NewId();
        var other = NewId();
        var index = e.SummariesDbPath;
        var old = DateTime.UtcNow.AddDays(-32);
        string Db(string id) => Path.Combine(e.ConvDir, id + ".db");
        string Brain(string id) => Path.Combine(e.BrainDir, id);
        bool Row(string id) => ExecSql(index, "SELECT count(*) FROM conversation_summaries WHERE conversation_id=$id",
            ("$id", id)) == 1;
        CreateModernSummariesSchema(index);
        var hub = new List<byte>();
        void Add(string id, string? up, int depth, bool workflow = false)
        {
            var meta = workflow ? BuildWorkflowMeta(owner, 7)
                : up == null ? BuildRootMeta(id) : BuildChildMeta(up, owner);
            SeedModernSession(e, id, up, depth, workflow || up != null ? "agent" : "", meta, old,
                addBrain: workflow || up != null);
            hub.AddRange(BuildHubSummaryEntry(id, WrapRawSummary(meta)));
        }
        Add(owner, null, 0);
        Add(other, null, 0);
        Add(first, owner, 1);
        if (scenario is "RootGone" or "Scheduler" or "RootUnknown") Add(parent, null, 0, true);
        else Add(parent, owner, 1);
        bool deep = scenario.StartsWith("Leaf", StringComparison.Ordinal) || scenario is "Order" or "Reverse";
        if (deep)
        {
            Add(middle, parent, 2);
            Add(leaf, middle, 3);
        }
        for (int i = 4; i < dbCount; i++) SeedType22Database(e, NewId(), other);
        if (dbCount > 0) Assert(Directory.GetFiles(e.ConvDir, "*.db").Length == dbCount, "fixture size");
        File.WriteAllBytes(Path.Combine(e.AgyDir, "agyhub_summaries_proto.pb"), hub.ToArray());

        void AddIncoming(string mode)
        {
            string clause = mode switch
            {
                "ForeignSetNull" => " ON DELETE SET NULL",
                "ForeignCascade" => " ON DELETE CASCADE",
                _ => " ON DELETE RESTRICT"
            };
            if (mode == "ForeignComposite")
            {
                ExecSql(index, """
                    CREATE UNIQUE INDEX fixture_pair ON conversation_summaries(conversation_id, status);
                    CREATE TABLE incoming(id TEXT, state TEXT, FOREIGN KEY (id,state)
                        REFERENCES conversation_summaries(conversation_id,status) ON DELETE CASCADE);
                    INSERT INTO incoming SELECT conversation_id,status FROM conversation_summaries WHERE conversation_id=$c;
                    """, ("$c", parent));
            }
            else
            {
                string fk = mode == "UnrelatedTable" ? "" : " REFERENCES conversation_summaries(conversation_id)" + clause;
                ExecSql(index, "CREATE TABLE incoming(id TEXT" + fk + "); INSERT INTO incoming VALUES ($c);", ("$c", parent));
            }
            Assert(ExecSql(index, "SELECT count(*) FROM pragma_foreign_key_check") == 0, "invalid fixture");
        }
        bool preflight = scenario.StartsWith("Foreign", StringComparison.Ordinal);
        bool success = scenario is "Order" or "Reverse" or "UnrelatedTable";
        if (preflight || scenario == "UnrelatedTable") AddIncoming(scenario);
        bool early = scenario == "EarlyReference";
        bool changed = false;
        bool backedUp = false;
        if (early)
        {
            e.TestClientStarted = () =>
            {
                if (backedUp && !changed)
                {
                    Assert(File.Exists(Db(first)) && !File.Exists(e.MarkerPath), "wrong injection boundary");
                    ExecSql(Db(other), "INSERT INTO parent_references VALUES(0,$d)", ("$d",BuildType22Ref(parent)));
                    changed = true;
                }
                return false;
            };
        }
        void Mutate()
        {
            if (changed || early || preflight || success || File.Exists(Db(first))) return;
            Assert(File.Exists(Db(parent)) && Row(parent), "unexpected batch order");
            switch (scenario)
            {
                case "LeafPin": File.WriteAllText(Path.Combine(e.AnnotDir, leaf + ".pbtxt"), "pinned: true"); break;
                case "LeafArchive": ExecSql(index, "UPDATE conversations_fts SET archived=1 WHERE conversation_id=$id", ("$id",leaf)); break;
                case "LeafRunning": ExecSql(index, "UPDATE conversation_summaries SET not_fully_idle=1 WHERE conversation_id=$id", ("$id",leaf)); break;
                case "LeafWork": File.WriteAllText(Path.Combine(Brain(leaf), "new-work.md"), "fixture"); break;
                case "LeafWhitelist": File.WriteAllText(Path.Combine(e.SelfDir, "keep_ids.txt"), leaf); break;
                case "RootGone":
                case "Scheduler": File.Move(Db(owner), Path.Combine(e.SelfDir, "moved.db")); break;
                case "RootUnknown": File.WriteAllText(Db(owner) + ".pending", "fixture"); break;
                case "TargetUnknown": File.WriteAllText(Path.Combine(e.AnnotDir, parent + ".new"), "fixture"); break;
                case "Conflict": ExecSql(index, "UPDATE conversation_parents SET parent_id=$o WHERE conversation_id=$p",
                    ("$o",other), ("$p",parent)); break;
                case "LateForeignKey": AddIncoming("ForeignCascade"); break;
                default: throw new InvalidOperationException(scenario);
            }
            changed = true;
        }

        if (recycle)
        {
            string bin = Directory.CreateDirectory(Path.Combine(path, "bin")).FullName;
            e.Deleter.TestRecycleInvoker = paths =>
            {
                foreach (string p in paths)
                {
                    Assert(Path.GetFullPath(p).StartsWith(Path.GetFullPath(path) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase), "scope");
                    string dest = Path.Combine(bin, Guid.NewGuid().ToString("N"));
                    if (Directory.Exists(p)) Directory.Move(p, dest);
                    else File.Move(p, dest);
                }
                Mutate();
                return (0, false);
            };
        }
        var options = new CleanupOptions { AutoMode = true, UseRecycleBin = recycle, Notify = false, GraceMinutes = 0 };
        var view = e.Scan(options);
        Assert(view.TargetConvIdsForDb.SetEquals(deep ? [first, parent, middle, leaf] : [first, parent]), "initial targets");
        int rc;
        if (scenario == "Scheduler")
        {
            rc = SchedulerHelper.RunAutoMode(options, e, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), (_,_) => {});
            Assert(changed && !File.Exists(Db(owner)) && File.Exists(Path.Combine(e.SelfDir, "moved.db")),
                "owner disappeared during recycle");
            Assert(SchedulerHelper.LoadState(e.SelfDir).LastFullCleanTs == 0, "incomplete clean advanced schedule");
        }
        else
        {
            var res = e.Apply(view, options,
                onLog: msg => backedUp |= msg.StartsWith("[备份]", StringComparison.Ordinal),
                onProgress: (_, _, _) => Mutate());
            rc = res.ExitCode;
            if (success) Assert(res.Verification?.Passed == true, "post-check");
        }
        Assert(File.Exists(Db(other)) && Row(other), "unrelated root changed");
        if (success)
        {
            Assert(rc == 0 && view.TargetConvIdsForDb.All(id => !File.Exists(Db(id)) && !Row(id) && !Directory.Exists(Brain(id))),
                "clean chain failed");
            return;
        }
        Assert(rc != 0, "reported success");
        if (early)
        {
            Assert(changed && File.Exists(Db(first)) && File.Exists(Db(parent)) && Row(parent) && Directory.Exists(Brain(parent)),
                "new reference was not detected before first delete");
            return;
        }
        if (preflight)
            Assert(File.Exists(Db(first)) && !File.Exists(e.MarkerPath), "preflight wrote files or marker");
        else Assert(changed && File.Exists(e.MarkerPath), "change missed or incomplete marker absent");
        foreach (string id in view.TargetConvIdsForDb.Where(id => id != first))
            Assert(File.Exists(Db(id)) && Row(id) && Directory.Exists(Brain(id)), "protected branch damaged");
        if (scenario == "LeafWork") Assert(File.Exists(Path.Combine(Brain(leaf), "new-work.md")), "lost work");
        if (preflight || scenario == "LateForeignKey")
            Assert(ExecSql(index, "SELECT count(*) FROM incoming WHERE id=$c", ("$c",parent)) == 1, "incoming row changed");
    }
}
