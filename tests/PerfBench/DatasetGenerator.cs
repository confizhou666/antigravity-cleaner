using System.Buffers.Binary;
using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner.PerfBench;

internal sealed record DatasetFingerprint(
    int Scale,
    int GeneratorVersion,
    int Seed,
    string CreatedUtc,
    string Sha256);

internal sealed class DatasetManifest
{
    [JsonPropertyName("scale")] public int Scale { get; set; }
    [JsonPropertyName("generatorVersion")] public int GeneratorVersion { get; set; }
    [JsonPropertyName("seed")] public int Seed { get; set; }
    [JsonPropertyName("createdUtc")] public string CreatedUtc { get; set; } = "";
    [JsonPropertyName("selfDir")] public string SelfDir { get; set; } = "";
    [JsonPropertyName("geminiDir")] public string GeminiDir { get; set; } = "";
    [JsonPropertyName("appDataAgy")] public string AppDataAgy { get; set; } = "";
    [JsonPropertyName("appDataGemini")] public string AppDataGemini { get; set; } = "";
    [JsonPropertyName("localUpdater")] public string LocalUpdater { get; set; } = "";
    [JsonPropertyName("installedExe")] public string InstalledExe { get; set; } = "";
    [JsonPropertyName("activeRootIds")] public List<string> ActiveRootIds { get; set; } = [];
    [JsonPropertyName("missingRootIds")] public List<string> MissingRootIds { get; set; } = [];
    [JsonPropertyName("mutableIds")] public List<string> MutableIds { get; set; } = [];
    [JsonPropertyName("walTouchIds")] public List<string> WalTouchIds { get; set; } = [];
    [JsonPropertyName("type22Ids")] public List<string> Type22Ids { get; set; } = [];
}

internal static class DatasetGenerator
{
    internal const int CurrentGeneratorVersion = 2;
    internal const int DefaultSeed = 20261216;
    private readonly record struct ConvSpec(
        string Id,
        string ParentId,
        string RootId,
        int Depth,
        int? WorkflowStep,
        string AgentName,
        string Title,
        bool NotFullyIdle,
        bool Killed,
        DateTime LastModifiedUtc,
        DateTime LastInputUtc,
        bool ArchivedInSummary,
        bool ArchivedInFts,
        bool ArchivedInPbtxt,
        bool PinnedInPbtxt,
        bool StarredInPbtxt,
        bool HasPbtxt,
        bool CorruptSummary,
        bool MismatchDbStep,
        bool HasWorkFile,
        bool HasScratch,
        bool HasNonEmptyUpload,
        bool HasEmptyUpload,
        bool HasEmptyWorktree,
        bool HasNonEmptyWorktree,
        bool HasPresenceLock,
        bool IsMutable);

    private static string MakeUuid(int tag, int index)
    {
        int a = unchecked((int)(((uint)tag << 24) | ((uint)(index + 1) & 0x00FFFFFFu)));
        short b = (short)(index >> 16);
        short c = (short)(0x4000 | (index & 0x0FFF));
        var guid = new Guid(a, b, c, 0x80, 0x36, 0xAC, 0xCE, (byte)(tag & 0xFF), (byte)((index >> 8) & 0xFF), (byte)(index & 0xFF), 0x01);
        return guid.ToString("D");
    }

    private static void WriteVarUInt(List<byte> dst, uint value)
    {
        do
        {
            byte b = (byte)(value & 0x7Fu);
            value >>= 7;
            dst.Add(value > 0 ? (byte)(b | 0x80u) : b);
        } while (value > 0);
    }

    private static byte[] Field(uint field, ReadOnlySpan<byte> value)
    {
        var buf = new List<byte>(value.Length + 8);
        WriteVarUInt(buf, (field << 3) | 2u);
        WriteVarUInt(buf, (uint)value.Length);
        foreach (byte b in value) buf.Add(b);
        return buf.ToArray();
    }

    private static byte[] UuidField(uint field, string uuid)
        => Field(field, Encoding.ASCII.GetBytes(uuid));

    private static byte[] BuildMeta(string? parentId, string rootId, int? step)
    {
        if (step is int s)
        {
            var stepVarint = new List<byte>(4);
            WriteVarUInt(stepVarint, (uint)s);
            byte[] origin = [.. UuidField(1, rootId), 16, .. stepVarint];
            byte[] wf = [.. Field(1, origin), 24, 1];
            return [.. UuidField(6, rootId), .. Field(12, wf)];
        }
        if (!string.IsNullOrEmpty(parentId))
            return [.. UuidField(5, parentId), .. UuidField(6, rootId)];
        return UuidField(6, rootId);
    }

    private static byte[] BuildRawSummary(byte[] meta, bool archived)
    {
        byte[] f17 = Field(17, meta);
        if (!archived) return f17;
        return [.. Field(15, [32, 1]), .. f17];
    }

    private static byte[] BuildHubSummaryEntry(string id, byte[] rawSummary)
        => Field(1, [.. UuidField(1, id), .. Field(2, rawSummary)]);

    private static byte[] BuildHubMarkerEntry(string id, uint unixTs)
    {
        var ts = new List<byte>(6);
        WriteVarUInt(ts, unixTs);
        return Field(2, [.. UuidField(1, id), 16, .. ts]);
    }

    internal static DatasetManifest Generate(string dataRoot, int scale, int seed = DefaultSeed)
    {
        if (scale < 20)
            throw new ArgumentOutOfRangeException(nameof(scale), "Scale must be >= 20.");

        string selfDir = Path.Combine(dataRoot, "self");
        string geminiDir = Path.Combine(dataRoot, "gemini");
        string agyDir = Path.Combine(geminiDir, "antigravity");
        string convDir = Path.Combine(agyDir, "conversations");
        string brainDir = Path.Combine(agyDir, "brain");
        string annotDir = Path.Combine(agyDir, "annotations");
        string worktreesDir = Path.Combine(agyDir, "worktrees");
        string presenceDir = Path.Combine(agyDir, "presence");
        string daemonDir = Path.Combine(agyDir, "daemon");
        string crashesDir = Path.Combine(agyDir, "crashes");
        string globalScratchDir = Path.Combine(agyDir, "scratch");
        string chapterDir = Path.Combine(agyDir, "chapter_titles");
        string browserRecDir = Path.Combine(agyDir, "browser_recordings");
        string appDataAgy = Path.Combine(dataRoot, "app");
        string appDataGemini = Path.Combine(dataRoot, "old");
        string localUpdater = Path.Combine(dataRoot, "updater");
        string installedExe = Path.Combine(dataRoot, "client", "Antigravity.exe");

        foreach (string dir in new[]
        {
            selfDir, convDir, brainDir, annotDir, worktreesDir, presenceDir,
            daemonDir, crashesDir, globalScratchDir, chapterDir, browserRecDir,
            appDataAgy, appDataGemini, localUpdater, Path.GetDirectoryName(installedExe)!
        })
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(installedExe, "synthetic-installed-client");

        DateTime nowUtc = DateTime.UtcNow;
        DateTime oldUtc = nowUtc.AddDays(-18);
        DateTime veryOldUtc = nowUtc.AddDays(-40);
        DateTime recentUtc = nowUtc.AddDays(-2);
        const string zeroInput = "0001-01-01 00:00:00+00:00";

        int activeRootCount = Math.Max(2, (int)Math.Round(scale * 0.08));
        int missingGroupCount = Math.Max(1, scale / 200);
        const int missingChildrenPerGroup = 4;
        int missingChildrenTotal = missingGroupCount * missingChildrenPerGroup;
        int corruptRows = Math.Clamp(scale / 200, 1, 50);
        int mismatchRows = Math.Clamp(scale / 200, 1, 50);
        int remaining = Math.Max(6, scale - activeRootCount - missingChildrenTotal - corruptRows - mismatchRows);

        int nestedChainCount = Math.Max(2, (int)(remaining * 0.12) / 3);
        int nestedTotal = nestedChainCount * 3;
        int rest = Math.Max(2, remaining - nestedTotal);
        int ordinaryCount = rest / 2;
        int workflowCount = rest - ordinaryCount;
        int type22Count = Math.Clamp(scale / 100, 1, 100);

        var specs = new List<ConvSpec>(scale + 16);
        var activeRootIds = new List<string>(activeRootCount);
        var missingRootIds = new List<string>(missingGroupCount);
        var mutableIds = new List<string>(scale);
        var walTouchIds = new List<string>(Math.Max(1, scale / 20));
        var whitelistLines = new List<string> { "# PerfBench Whitelist" };

        int seq = 0;

        // 1. Active Top-Level Roots (depth = 0)
        for (int i = 0; i < activeRootCount; i++)
        {
            string id = MakeUuid(1, seq++);
            activeRootIds.Add(id);
            bool recent = i % 2 == 0;
            bool archSummary = i % 19 == 5;
            bool archFts = i % 23 == 7;
            bool archPbtxt = i % 29 == 11;
            bool pinned = i % 37 == 3;
            bool starred = i % 41 == 9;
            specs.Add(new ConvSpec(
                Id: id, ParentId: "", RootId: id, Depth: 0, WorkflowStep: null,
                AgentName: "", Title: $"Main Workspace {i}",
                NotFullyIdle: false, Killed: false,
                LastModifiedUtc: recent ? recentUtc : oldUtc,
                LastInputUtc: recent ? recentUtc : oldUtc,
                ArchivedInSummary: archSummary, ArchivedInFts: archFts, ArchivedInPbtxt: archPbtxt,
                PinnedInPbtxt: pinned, StarredInPbtxt: starred,
                HasPbtxt: archPbtxt || pinned || starred || i % 4 == 0,
                CorruptSummary: false, MismatchDbStep: false,
                HasWorkFile: i % 5 == 0, HasScratch: i % 3 == 0,
                HasNonEmptyUpload: false, HasEmptyUpload: false,
                HasEmptyWorktree: false, HasNonEmptyWorktree: false,
                HasPresenceLock: recent && i % 4 == 0, IsMutable: false));
        }

        // Keep one dedicated live root index for protected branches (non-archived, non-whitelisted)
        // Ensure activeRootIds[0] is clean and eligible as parent for normal expired subagents.
        string cleanPrimaryRoot = activeRootIds[0];
        specs[0] = specs[0] with
        {
            ArchivedInSummary = false, ArchivedInFts = false, ArchivedInPbtxt = false,
            PinnedInPbtxt = false, StarredInPbtxt = false,
            LastModifiedUtc = recentUtc, LastInputUtc = recentUtc
        };

        string PickCleanRoot(int idx)
        {
            // Keep first 75% of roots mostly clean so expired children actually test expiry vs protection.
            int pool = Math.Max(1, (activeRootIds.Count * 3) / 4);
            int rIdx = idx % pool;
            var rSpec = specs[rIdx];
            if (rSpec.ArchivedInSummary || rSpec.ArchivedInFts || rSpec.ArchivedInPbtxt || rSpec.PinnedInPbtxt || rSpec.StarredInPbtxt)
                return cleanPrimaryRoot;
            return activeRootIds[rIdx];
        }

        // Whitelist ~0.5% of roots (mix of full UUID and 8-char prefix, never cleanPrimaryRoot)
        int wlTarget = Math.Clamp(scale / 200, 2, 40);
        for (int i = 0; i < wlTarget && i + 1 < activeRootIds.Count; i++)
        {
            string wId = activeRootIds[activeRootIds.Count - 1 - i];
            whitelistLines.Add(i % 2 == 0 ? wId : wId[..8]);
        }

        // 2. Missing-Root Confirmation Groups (workflows & ordinary subagents whose root is absent)
        for (int g = 0; g < missingGroupCount; g++)
        {
            string missingRoot = MakeUuid(2, g);
            missingRootIds.Add(missingRoot);
            for (int c = 0; c < missingChildrenPerGroup; c++)
            {
                string id = MakeUuid(3, seq++);
                bool isWf = c % 2 == 0;
                specs.Add(new ConvSpec(
                    Id: id,
                    ParentId: isWf ? "" : missingRoot,
                    RootId: missingRoot,
                    Depth: isWf ? 0 : 1,
                    WorkflowStep: isWf ? (c / 2) + 1 : null,
                    AgentName: isWf ? "workflow_worker" : "worker",
                    Title: $"Orphaned Branch {g}-{c}",
                    NotFullyIdle: false, Killed: true,
                    LastModifiedUtc: oldUtc, LastInputUtc: DateTime.MinValue,
                    ArchivedInSummary: false, ArchivedInFts: false, ArchivedInPbtxt: false,
                    PinnedInPbtxt: false, StarredInPbtxt: false,
                    HasPbtxt: false, CorruptSummary: false, MismatchDbStep: false,
                    HasWorkFile: false, HasScratch: false,
                    HasNonEmptyUpload: false, HasEmptyUpload: isWf,
                    HasEmptyWorktree: false, HasNonEmptyWorktree: false,
                    HasPresenceLock: false, IsMutable: false));
            }
        }

        // 3. Multi-Level Nested Branches (depth 1 -> depth 2 -> depth 3)
        for (int ch = 0; ch < nestedChainCount; ch++)
        {
            string root = PickCleanRoot(ch);
            bool activeGrandchild = ch % 2 == 1;
            string d1 = MakeUuid(4, seq++);
            string d2 = MakeUuid(4, seq++);
            string d3 = MakeUuid(4, seq++);

            specs.Add(new ConvSpec(
                Id: d1, ParentId: root, RootId: root, Depth: 1, WorkflowStep: null,
                AgentName: "planner", Title: $"Nested L1 #{ch}",
                NotFullyIdle: false, Killed: false,
                LastModifiedUtc: oldUtc, LastInputUtc: DateTime.MinValue,
                ArchivedInSummary: false, ArchivedInFts: false, ArchivedInPbtxt: false,
                PinnedInPbtxt: false, StarredInPbtxt: false, HasPbtxt: false,
                CorruptSummary: false, MismatchDbStep: false,
                HasWorkFile: false, HasScratch: false, HasNonEmptyUpload: false, HasEmptyUpload: false,
                HasEmptyWorktree: false, HasNonEmptyWorktree: false, HasPresenceLock: false, IsMutable: false));

            specs.Add(new ConvSpec(
                Id: d2, ParentId: d1, RootId: root, Depth: 2, WorkflowStep: null,
                AgentName: "subplanner", Title: $"Nested L2 #{ch}",
                NotFullyIdle: false, Killed: false,
                LastModifiedUtc: oldUtc, LastInputUtc: DateTime.MinValue,
                ArchivedInSummary: false, ArchivedInFts: false, ArchivedInPbtxt: false,
                PinnedInPbtxt: false, StarredInPbtxt: false, HasPbtxt: false,
                CorruptSummary: false, MismatchDbStep: false,
                HasWorkFile: false, HasScratch: false, HasNonEmptyUpload: false, HasEmptyUpload: false,
                HasEmptyWorktree: false, HasNonEmptyWorktree: false, HasPresenceLock: false, IsMutable: false));

            specs.Add(new ConvSpec(
                Id: d3, ParentId: d2, RootId: root, Depth: 3, WorkflowStep: null,
                AgentName: "leaf_worker", Title: $"Nested L3 #{ch}",
                NotFullyIdle: false, Killed: false,
                LastModifiedUtc: activeGrandchild ? recentUtc : veryOldUtc,
                LastInputUtc: activeGrandchild ? recentUtc : DateTime.MinValue,
                ArchivedInSummary: false, ArchivedInFts: false, ArchivedInPbtxt: false,
                PinnedInPbtxt: false, StarredInPbtxt: false, HasPbtxt: false,
                CorruptSummary: false, MismatchDbStep: false,
                HasWorkFile: false, HasScratch: false, HasNonEmptyUpload: false, HasEmptyUpload: false,
                HasEmptyWorktree: false, HasNonEmptyWorktree: false, HasPresenceLock: false, IsMutable: false));
        }

        // Ensure enough clean mutable items (>= 55% of scale) for delta1 / delta5 / delta50 scenarios
        int mutableNeeded = Math.Min(ordinaryCount + workflowCount, (int)Math.Ceiling(scale * 0.56));
        int mutableAssigned = 0;

        // 4. Ordinary Subagents (depth = 1)
        for (int i = 0; i < ordinaryCount; i++)
        {
            string id = MakeUuid(5, seq++);
            string root = PickCleanRoot(i);
            bool makeMutable = mutableAssigned < mutableNeeded;
            if (makeMutable)
            {
                mutableAssigned++;
                mutableIds.Add(id);
            }

            bool recent = i % 3 == 1;
            bool notIdle = !makeMutable && i % 17 == 0;
            bool archSum = !makeMutable && i % 29 == 3;
            bool archFts = !makeMutable && i % 31 == 5;
            bool archPb = !makeMutable && i % 37 == 7;
            bool pinned = !makeMutable && i % 43 == 11;
            bool starred = !makeMutable && i % 47 == 13;
            bool workFile = !makeMutable && i % 23 == 2;
            bool scratch = !makeMutable && i % 29 == 4;
            bool nonEmptyUpload = !makeMutable && i % 41 == 6;
            bool nonEmptyTree = !makeMutable && i % 53 == 8;

            specs.Add(new ConvSpec(
                Id: id, ParentId: root, RootId: root, Depth: 1, WorkflowStep: null,
                AgentName: "worker", Title: $"Subagent Task #{i}",
                NotFullyIdle: notIdle, Killed: !recent,
                LastModifiedUtc: recent ? recentUtc : oldUtc,
                LastInputUtc: DateTime.MinValue,
                ArchivedInSummary: archSum, ArchivedInFts: archFts, ArchivedInPbtxt: archPb,
                PinnedInPbtxt: pinned, StarredInPbtxt: starred,
                HasPbtxt: makeMutable || archPb || pinned || starred,
                CorruptSummary: false, MismatchDbStep: false,
                HasWorkFile: workFile, HasScratch: scratch,
                HasNonEmptyUpload: nonEmptyUpload, HasEmptyUpload: !nonEmptyUpload && i % 11 == 0,
                HasEmptyWorktree: !nonEmptyTree && i % 13 == 0, HasNonEmptyWorktree: nonEmptyTree,
                HasPresenceLock: recent && i % 15 == 0, IsMutable: makeMutable));
        }

        // 5. Dynamic Workflows (depth = 0, step = 1..5)
        for (int i = 0; i < workflowCount; i++)
        {
            string id = MakeUuid(6, seq++);
            string root = PickCleanRoot(i + 7);
            bool makeMutable = mutableAssigned < mutableNeeded;
            if (makeMutable)
            {
                mutableAssigned++;
                mutableIds.Add(id);
            }

            bool recent = i % 2 == 1;
            bool notIdle = !makeMutable && i % 19 == 0;
            bool archSum = !makeMutable && i % 31 == 3;
            bool archPb = !makeMutable && i % 37 == 5;
            bool workFile = !makeMutable && i % 29 == 9;

            specs.Add(new ConvSpec(
                Id: id, ParentId: "", RootId: root, Depth: 0, WorkflowStep: (i % 5) + 1,
                AgentName: "workflow_worker", Title: $"Workflow Step {(i % 5) + 1} #{i}",
                NotFullyIdle: notIdle, Killed: !recent,
                LastModifiedUtc: recent ? recentUtc : oldUtc,
                LastInputUtc: DateTime.MinValue,
                ArchivedInSummary: archSum, ArchivedInFts: false, ArchivedInPbtxt: archPb,
                PinnedInPbtxt: false, StarredInPbtxt: false,
                HasPbtxt: makeMutable || archPb,
                CorruptSummary: false, MismatchDbStep: false,
                HasWorkFile: workFile, HasScratch: false,
                HasNonEmptyUpload: false, HasEmptyUpload: i % 7 == 0,
                HasEmptyWorktree: i % 17 == 0, HasNonEmptyWorktree: false,
                HasPresenceLock: false, IsMutable: makeMutable));
        }

        // 6. Anomalous index rows: missing raw_summary + mismatched workflow db
        for (int i = 0; i < corruptRows; i++)
        {
            string id = MakeUuid(7, seq++);
            string root = activeRootIds[i % activeRootIds.Count];
            specs.Add(new ConvSpec(
                Id: id, ParentId: root, RootId: root, Depth: 1, WorkflowStep: null,
                AgentName: "legacy_worker", Title: $"Null Summary Row #{i}",
                NotFullyIdle: false, Killed: false,
                LastModifiedUtc: oldUtc, LastInputUtc: DateTime.MinValue,
                ArchivedInSummary: false, ArchivedInFts: false, ArchivedInPbtxt: false,
                PinnedInPbtxt: false, StarredInPbtxt: false, HasPbtxt: false,
                CorruptSummary: true, MismatchDbStep: false,
                HasWorkFile: false, HasScratch: false, HasNonEmptyUpload: false, HasEmptyUpload: false,
                HasEmptyWorktree: false, HasNonEmptyWorktree: false, HasPresenceLock: false, IsMutable: false));
        }

        for (int i = 0; i < mismatchRows; i++)
        {
            string id = MakeUuid(8, seq++);
            string root = activeRootIds[i % activeRootIds.Count];
            specs.Add(new ConvSpec(
                Id: id, ParentId: "", RootId: root, Depth: 0, WorkflowStep: 4,
                AgentName: "workflow_worker", Title: $"Mismatched Step Row #{i}",
                NotFullyIdle: false, Killed: false,
                LastModifiedUtc: oldUtc, LastInputUtc: DateTime.MinValue,
                ArchivedInSummary: false, ArchivedInFts: false, ArchivedInPbtxt: false,
                PinnedInPbtxt: false, StarredInPbtxt: false, HasPbtxt: false,
                CorruptSummary: false, MismatchDbStep: true,
                HasWorkFile: false, HasScratch: false, HasNonEmptyUpload: false, HasEmptyUpload: false,
                HasEmptyWorktree: false, HasNonEmptyWorktree: false, HasPresenceLock: false, IsMutable: false));
        }

        // Select ~5% of specs for WAL touch in Scenario 7
        int walTouchTarget = Math.Max(1, specs.Count / 20);
        for (int i = 0; i < walTouchTarget && i < specs.Count; i++)
            walTouchIds.Add(specs[i].Id);

        File.WriteAllLines(Path.Combine(selfDir, "keep_ids.txt"), whitelistLines, new UTF8Encoding(false));

        // Build conversation_summaries.db in one fast single transaction + build agyhub_summaries_proto.pb
        string summariesDb = Path.Combine(agyDir, "conversation_summaries.db");
        string hubPath = Path.Combine(agyDir, "agyhub_summaries_proto.pb");
        var metaByIndex = new byte[specs.Count][];

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = summariesDb, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
        {
            db.Open();
            using (var pragma = db.CreateCommand())
            {
                pragma.CommandText = """
                    PRAGMA journal_mode=DELETE;
                    PRAGMA synchronous=OFF;
                    PRAGMA temp_store=MEMORY;
                    CREATE TABLE conversation_summaries(
                        conversation_id TEXT PRIMARY KEY,
                        parent_conversation_id TEXT,
                        nesting_depth INTEGER,
                        agent_name TEXT,
                        title TEXT,
                        status TEXT,
                        not_fully_idle INTEGER,
                        killed INTEGER,
                        source TEXT,
                        last_modified_time TEXT,
                        last_user_input_time TEXT,
                        raw_summary BLOB);
                    CREATE TABLE conversations_fts(conversation_id TEXT, archived INTEGER);
                    CREATE TABLE conversation_parents(conversation_id TEXT PRIMARY KEY, parent_id TEXT NOT NULL) WITHOUT ROWID;
                    """;
                pragma.ExecuteNonQuery();
            }

            using var tx = db.BeginTransaction();
            using var insSum = db.CreateCommand();
            insSum.Transaction = tx;
            insSum.CommandText = """
                INSERT INTO conversation_summaries VALUES
                ($cid, $pid, $depth, $agent, $title, 'CASCADE_RUN_STATUS_IDLE', $nfi, $killed, '', $lmt, $lut, $raw)
                """;
            var pCid = insSum.Parameters.Add("$cid", SqliteType.Text);
            var pPid = insSum.Parameters.Add("$pid", SqliteType.Text);
            var pDepth = insSum.Parameters.Add("$depth", SqliteType.Integer);
            var pAgent = insSum.Parameters.Add("$agent", SqliteType.Text);
            var pTitle = insSum.Parameters.Add("$title", SqliteType.Text);
            var pNfi = insSum.Parameters.Add("$nfi", SqliteType.Integer);
            var pKilled = insSum.Parameters.Add("$killed", SqliteType.Integer);
            var pLmt = insSum.Parameters.Add("$lmt", SqliteType.Text);
            var pLut = insSum.Parameters.Add("$lut", SqliteType.Text);
            var pRaw = insSum.Parameters.Add("$raw", SqliteType.Blob);

            using var insFts = db.CreateCommand();
            insFts.Transaction = tx;
            insFts.CommandText = "INSERT INTO conversations_fts VALUES ($cid, $arch)";
            var fCid = insFts.Parameters.Add("$cid", SqliteType.Text);
            var fArch = insFts.Parameters.Add("$arch", SqliteType.Integer);

            using var insPar = db.CreateCommand();
            insPar.Transaction = tx;
            insPar.CommandText = "INSERT INTO conversation_parents VALUES ($cid, $pid)";
            var parCid = insPar.Parameters.Add("$cid", SqliteType.Text);
            var parPid = insPar.Parameters.Add("$pid", SqliteType.Text);

            using var hubFs = new FileStream(hubPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072);
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                byte[] meta = BuildMeta(string.IsNullOrEmpty(s.ParentId) ? null : s.ParentId, s.RootId, s.WorkflowStep);
                metaByIndex[i] = s.MismatchDbStep
                    ? BuildMeta(null, s.RootId, 99)
                    : meta;

                byte[]? rawSummary = s.CorruptSummary ? null : BuildRawSummary(meta, s.ArchivedInSummary);

                pCid.Value = s.Id;
                pPid.Value = s.ParentId;
                pDepth.Value = s.Depth;
                pAgent.Value = s.AgentName;
                pTitle.Value = s.Title;
                pNfi.Value = s.NotFullyIdle ? 1 : 0;
                pKilled.Value = s.Killed ? 1 : 0;
                pLmt.Value = s.LastModifiedUtc.ToString("O");
                pLut.Value = s.LastInputUtc == DateTime.MinValue ? zeroInput : s.LastInputUtc.ToString("O");
                pRaw.Value = (object?)rawSummary ?? DBNull.Value;
                insSum.ExecuteNonQuery();

                fCid.Value = s.Id;
                fArch.Value = s.ArchivedInFts ? 1 : 0;
                insFts.ExecuteNonQuery();

                if (!string.IsNullOrEmpty(s.ParentId))
                {
                    parCid.Value = s.Id;
                    parPid.Value = s.ParentId;
                    insPar.ExecuteNonQuery();
                }

                if (rawSummary != null)
                {
                    byte[] hubEntry = BuildHubSummaryEntry(s.Id, rawSummary);
                    hubFs.Write(hubEntry, 0, hubEntry.Length);
                }
            }

            // Include 5 non-local Hub markers (remote/unpulled timestamps, matching desktop v2.41.1)
            for (int m = 0; m < 5; m++)
            {
                byte[] marker = BuildHubMarkerEntry(MakeUuid(9, m), 1765800000u + (uint)m);
                hubFs.Write(marker, 0, marker.Length);
            }

            tx.Commit();
        }

        // Create individual conversations/<id>.db + brain/<id> + annotations/<id>.pbtxt + worktrees/presence in parallel
        int dop = Math.Clamp(Environment.ProcessorCount, 4, 8);
        Parallel.For(0, specs.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, i =>
        {
            var s = specs[i];
            DateTime artifactUtc = s.LastModifiedUtc;

            // 1. Individual conversation SQLite DB
            string convDbPath = Path.Combine(convDir, s.Id + ".db");
            using (var cdb = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = convDbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            {
                cdb.Open();
                using var cmd = cdb.CreateCommand();
                cmd.CommandText = """
                    PRAGMA journal_mode=MEMORY;
                    PRAGMA synchronous=OFF;
                    CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER);
                    INSERT INTO trajectory_meta VALUES ($cid, 4);
                    CREATE TABLE parent_references(idx INTEGER, data BLOB);
                    CREATE TABLE trajectory_metadata_blob(data BLOB);
                    INSERT INTO trajectory_metadata_blob VALUES ($blob);
                    """;
                cmd.Parameters.AddWithValue("$cid", s.Id);
                cmd.Parameters.Add("$blob", SqliteType.Blob).Value = metaByIndex[i];
                cmd.ExecuteNonQuery();
            }
            File.SetLastWriteTimeUtc(convDbPath, artifactUtc);

            // 2. brain/<id> workspace tree
            string brainRoot = Path.Combine(brainDir, s.Id);
            string sysGen = Path.Combine(brainRoot, ".system_generated");
            string logsDir = Path.Combine(sysGen, "logs");
            Directory.CreateDirectory(logsDir);
            string transcript = Path.Combine(logsDir, "transcript.jsonl");
            File.WriteAllText(transcript,
                $"{{\"type\":\"PLANNER_RESPONSE\",\"content\":\"synthetic trace {s.Id} step {s.WorkflowStep ?? 0}\"}}\n",
                new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(transcript, artifactUtc);

            if (s.HasEmptyUpload)
            {
                string upDir = Path.Combine(brainRoot, ".user_uploaded");
                Directory.CreateDirectory(upDir);
                Directory.SetLastWriteTimeUtc(upDir, artifactUtc);
            }
            else if (s.HasNonEmptyUpload)
            {
                string upDir = Path.Combine(brainRoot, ".user_uploaded");
                Directory.CreateDirectory(upDir);
                string upFile = Path.Combine(upDir, "user_doc.txt");
                File.WriteAllText(upFile, "keep");
                File.SetLastWriteTimeUtc(upFile, artifactUtc);
                Directory.SetLastWriteTimeUtc(upDir, artifactUtc);
            }

            if (s.HasScratch)
            {
                string scDir = Path.Combine(brainRoot, "scratch");
                Directory.CreateDirectory(scDir);
                string scFile = Path.Combine(scDir, "draft.txt");
                File.WriteAllText(scFile, "scratch-payload");
                File.SetLastWriteTimeUtc(scFile, artifactUtc);
                Directory.SetLastWriteTimeUtc(scDir, artifactUtc);
            }

            if (s.HasWorkFile)
            {
                string deliv = Path.Combine(brainRoot, "deliverable.md");
                File.WriteAllText(deliv, "# Deliverable\nkeep\n");
                File.SetLastWriteTimeUtc(deliv, artifactUtc);
            }

            Directory.SetLastWriteTimeUtc(logsDir, artifactUtc);
            Directory.SetLastWriteTimeUtc(sysGen, artifactUtc);
            Directory.SetLastWriteTimeUtc(brainRoot, artifactUtc);

            // 3. Worktree
            if (s.HasEmptyWorktree)
            {
                string wt = Path.Combine(worktreesDir, s.Id);
                Directory.CreateDirectory(wt);
                Directory.SetLastWriteTimeUtc(wt, artifactUtc);
            }
            else if (s.HasNonEmptyWorktree)
            {
                string wt = Path.Combine(worktreesDir, s.Id);
                Directory.CreateDirectory(wt);
                string wf = Path.Combine(wt, "code.cs");
                File.WriteAllText(wf, "// worktree");
                File.SetLastWriteTimeUtc(wf, artifactUtc);
                Directory.SetLastWriteTimeUtc(wt, artifactUtc);
            }

            // 4. Annotation .pbtxt
            if (s.HasPbtxt)
            {
                var sb = new StringBuilder();
                sb.Append("archived: ").Append(s.ArchivedInPbtxt ? "true" : "false").Append('\n');
                if (s.PinnedInPbtxt) sb.Append("pinned: true\n");
                if (s.StarredInPbtxt) sb.Append("starred: true\n");
                sb.Append("title: \"").Append(s.Title).Append("\"\n");
                string pbtxt = Path.Combine(annotDir, s.Id + ".pbtxt");
                File.WriteAllText(pbtxt, sb.ToString(), new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(pbtxt, artifactUtc);
            }

            // 5. Presence lock
            if (s.HasPresenceLock)
            {
                string lockPath = Path.Combine(presenceDir, s.Id + ".lock");
                File.WriteAllBytes(lockPath, []);
                File.SetLastWriteTimeUtc(lockPath, artifactUtc);
            }
        });

        // 7. Type-22 Detached Reference DBs (no summary row, valid parent_references pointing to cleanPrimaryRoot)
        var type22Ids = new List<string>(type22Count);
        for (int i = 0; i < type22Count; i++)
        {
            string id = MakeUuid(10, i);
            type22Ids.Add(id);
            string dbPath = Path.Combine(convDir, id + ".db");
            byte[] refBlob = [.. UuidField(1, MakeUuid(11, i)), 16, 1, .. UuidField(6, cleanPrimaryRoot)];
            using (var rdb = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            {
                rdb.Open();
                using var cmd = rdb.CreateCommand();
                cmd.CommandText = """
                    PRAGMA journal_mode=MEMORY;
                    PRAGMA synchronous=OFF;
                    CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER);
                    INSERT INTO trajectory_meta VALUES ($cid, 22);
                    CREATE TABLE parent_references(data BLOB);
                    INSERT INTO parent_references VALUES ($blob);
                    """;
                cmd.Parameters.AddWithValue("$cid", id);
                cmd.Parameters.Add("$blob", SqliteType.Blob).Value = refBlob;
                cmd.ExecuteNonQuery();
            }
            File.SetLastWriteTimeUtc(dbPath, oldUtc);
        }

        // 8. Realistic caches, updater, daemon, crashes, global scratch, chapter_titles, browser_recordings
        string[] cacheDirs =
        [
            Path.Combine(appDataAgy, "Cache"),
            Path.Combine(appDataAgy, "Code Cache"),
            Path.Combine(appDataAgy, "Partitions", "part0", "Cache")
        ];
        foreach (string cd in cacheDirs)
        {
            Directory.CreateDirectory(cd);
            for (int f = 0; f < 8; f++)
                File.WriteAllBytes(Path.Combine(cd, $"cache_{f}.bin"), new byte[1024]);
        }

        string staleUpd = Path.Combine(localUpdater, "Antigravity-old.tmp");
        File.WriteAllBytes(staleUpd, new byte[4096]);
        File.SetLastWriteTimeUtc(staleUpd, oldUtc);

        string pendingDir = Path.Combine(localUpdater, "pending");
        Directory.CreateDirectory(pendingDir);
        string pendingExe = Path.Combine(pendingDir, "Antigravity-x64.exe");
        File.WriteAllBytes(pendingExe, new byte[4096]);
        File.SetLastWriteTimeUtc(pendingExe, oldUtc);

        for (int i = 0; i < 4; i++)
        {
            string df = Path.Combine(daemonDir, $"daemon_{i}.json");
            File.WriteAllText(df, "{\"pid\": 999999}");
            File.SetLastWriteTimeUtc(df, oldUtc);
        }

        for (int i = 0; i < 2; i++)
        {
            string cf = Path.Combine(crashesDir, $"crash_{i}.dmp");
            File.WriteAllBytes(cf, new byte[512]);
            File.SetLastWriteTimeUtc(cf, oldUtc);
        }

        string gs = Path.Combine(globalScratchDir, "global_note.txt");
        File.WriteAllText(gs, "global scratch");
        File.SetLastWriteTimeUtc(gs, oldUtc);

        if (activeRootIds.Count > 1)
        {
            File.WriteAllBytes(Path.Combine(chapterDir, activeRootIds[1] + ".pb"), [1, 2, 3]);
            Directory.CreateDirectory(Path.Combine(browserRecDir, activeRootIds[1]));
        }

        var manifest = new DatasetManifest
        {
            Scale = scale,
            GeneratorVersion = CurrentGeneratorVersion,
            Seed = seed,
            CreatedUtc = nowUtc.ToString("O"),
            SelfDir = selfDir,
            GeminiDir = geminiDir,
            AppDataAgy = appDataAgy,
            AppDataGemini = appDataGemini,
            LocalUpdater = localUpdater,
            InstalledExe = installedExe,
            ActiveRootIds = activeRootIds,
            MissingRootIds = missingRootIds,
            MutableIds = mutableIds,
            WalTouchIds = walTouchIds,
            Type22Ids = type22Ids
        };
        File.WriteAllText(Path.Combine(dataRoot, "manifest.json"), JsonSerializer.Serialize(manifest), Encoding.UTF8);
        return manifest;
    }

    internal static DatasetManifest LoadManifest(string dataRoot)
    {
        string json = File.ReadAllText(Path.Combine(dataRoot, "manifest.json"), Encoding.UTF8);
        return JsonSerializer.Deserialize<DatasetManifest>(json)
            ?? throw new InvalidDataException("Invalid manifest.json");
    }

    internal static DatasetFingerprint ComputeDatasetFingerprint(string scaleRoot, DatasetManifest m)
    {
        string agyDir = Path.Combine(m.GeminiDir, "antigravity");
        (string Name, string Path)[] inputs =
        [
            ("manifest.json", Path.Combine(scaleRoot, "manifest.json")),
            ("conversation_summaries.db", Path.Combine(agyDir, "conversation_summaries.db")),
            ("agyhub_summaries_proto.pb", Path.Combine(agyDir, "agyhub_summaries_proto.pb")),
            ("keep_ids.txt", Path.Combine(m.SelfDir, "keep_ids.txt"))
        ];

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        Span<byte> lenBuf = stackalloc byte[8];
        ReadOnlySpan<byte> zeroSep = [0];
        ReadOnlySpan<byte> missingTag = "<MISSING>\0"u8;

        foreach (var (name, path) in inputs)
        {
            hasher.AppendData(Encoding.UTF8.GetBytes(name));
            hasher.AppendData(zeroSep);
            if (!File.Exists(path))
            {
                hasher.AppendData(missingTag);
                continue;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            BinaryPrimitives.WriteInt64LittleEndian(lenBuf, fs.Length);
            hasher.AppendData(lenBuf);
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                hasher.AppendData(buffer, 0, read);
            hasher.AppendData(zeroSep);
        }

        string sha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        return new DatasetFingerprint(
            Scale: m.Scale,
            GeneratorVersion: m.GeneratorVersion,
            Seed: m.Seed,
            CreatedUtc: m.CreatedUtc ?? "",
            Sha256: sha256);
    }

    internal static CleanerEngine CreateEngine(DatasetManifest m, bool online) =>
        new(m.SelfDir, m.GeminiDir, m.AppDataAgy, m.AppDataGemini, m.LocalUpdater)
        {
            InstalledClientExeOverride = m.InstalledExe,
            TestVersionReader = _ => new Version(2, 41, 1, 0),
            TestRunningProcesses = online ? () => ["Antigravity (PID:4242)"] : () => []
        };

    internal static void MutateSessions(DatasetManifest m, IReadOnlyList<string> ids, int iterationSeed)
    {
        string convDir = Path.Combine(m.GeminiDir, "antigravity", "conversations");
        string annotDir = Path.Combine(m.GeminiDir, "antigravity", "annotations");
        int dop = Math.Clamp(Environment.ProcessorCount, 2, 16);
        Parallel.For(0, ids.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, i =>
        {
            string id = ids[i];
            string dbPath = Path.Combine(convDir, id + ".db");
            DateTime nextTime = File.GetLastWriteTimeUtc(dbPath).AddSeconds(1);
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"PRAGMA synchronous=OFF; PRAGMA user_version = {iterationSeed + 1};";
                cmd.ExecuteNonQuery();
            }
            File.SetLastWriteTimeUtc(dbPath, nextTime);

            string pbtxt = Path.Combine(annotDir, id + ".pbtxt");
            if (File.Exists(pbtxt))
            {
                File.WriteAllText(pbtxt, $"archived: false\ntitle: \"Mutated {id[..8]} r{iterationSeed}\"\n", new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(pbtxt, nextTime);
            }
        });
    }

    internal static SqliteConnection OpenWithCommittedWal(DatasetManifest m)
    {
        string dbPath = Path.Combine(m.GeminiDir, "antigravity", "conversation_summaries.db");
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        conn.Open();

        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
            pragma.ExecuteNonQuery();
        }

        using (var tx = conn.BeginTransaction())
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE conversation_summaries SET title = title || ' ' WHERE conversation_id = $cid";
            var p = cmd.Parameters.Add("$cid", SqliteType.Text);
            foreach (string id in m.WalTouchIds)
            {
                p.Value = id;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        string walPath = dbPath + "-wal";
        if (!File.Exists(walPath) || new FileInfo(walPath).Length == 0)
            throw new InvalidOperationException("Failed to create non-empty committed WAL.");

        return conn;
    }

    internal static void EnsureOfflineCheckpointed(DatasetManifest m)
    {
        string dbPath = Path.Combine(m.GeminiDir, "antigravity", "conversation_summaries.db");
        if (File.Exists(dbPath + "-wal") || File.Exists(dbPath + "-shm") || File.Exists(dbPath + "-journal"))
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;";
            cmd.ExecuteNonQuery();
        }
    }

    internal sealed record TreeMetadataSnapshot(
        int FileCount,
        long TotalBytes,
        string Sha256,
        Dictionary<string, (long Length, long LastWriteTicksUtc)> Entries);

    internal static TreeMetadataSnapshot CaptureTreeMetadataSnapshot(string rootDir)
    {
        string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        int prefixLen = fullRoot.Length + 1;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0
        };

        var items = new List<(string RelPath, long Length, long MtimeTicks)>(1024);
        var fse = new FileSystemEnumerable<(string RelPath, long Length, long MtimeTicks)>(
            fullRoot,
            (ref FileSystemEntry entry) =>
            {
                string fullPath = entry.ToFullPath();
                string rel = fullPath.Length > prefixLen
                    ? fullPath[prefixLen..].Replace('\\', '/')
                    : entry.FileName.ToString();
                return (rel, entry.Length, entry.LastWriteTimeUtc.UtcTicks);
            },
            enumOptions)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory
        };

        foreach (var item in fse)
            items.Add(item);

        items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelPath, b.RelPath));

        var entries = new Dictionary<string, (long Length, long LastWriteTicksUtc)>(items.Count, StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> metaBuf = stackalloc byte[16];
        ReadOnlySpan<byte> sep = [0];

        foreach (var (relPath, length, mtimeTicks) in items)
        {
            entries[relPath] = (length, mtimeTicks);
            totalBytes += length;
            hasher.AppendData(Encoding.UTF8.GetBytes(relPath.ToLowerInvariant()));
            hasher.AppendData(sep);
            BinaryPrimitives.WriteInt64LittleEndian(metaBuf[..8], length);
            BinaryPrimitives.WriteInt64LittleEndian(metaBuf[8..], mtimeTicks);
            hasher.AppendData(metaBuf);
            hasher.AppendData(sep);
        }

        string sha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        return new TreeMetadataSnapshot(items.Count, totalBytes, sha256, entries);
    }

    internal static List<string> DescribeTreeMetadataDiff(TreeMetadataSnapshot before, TreeMetadataSnapshot after, int maxItems = 15)
    {
        var diffs = new List<string>();
        foreach (var kv in before.Entries)
        {
            if (!after.Entries.TryGetValue(kv.Key, out var cur))
            {
                diffs.Add($"DELETED: {kv.Key} (len={kv.Value.Length})");
            }
            else if (cur.Length != kv.Value.Length || cur.LastWriteTicksUtc != kv.Value.LastWriteTicksUtc)
            {
                diffs.Add($"CHANGED: {kv.Key} (len {kv.Value.Length}->{cur.Length}, mtimeTicks {kv.Value.LastWriteTicksUtc}->{cur.LastWriteTicksUtc})");
            }
            if (diffs.Count >= maxItems) return diffs;
        }
        foreach (var kv in after.Entries)
        {
            if (!before.Entries.ContainsKey(kv.Key))
            {
                diffs.Add($"ADDED: {kv.Key} (len={kv.Value.Length})");
                if (diffs.Count >= maxItems) return diffs;
            }
        }
        return diffs;
    }

    internal static void CopyFilePreservingTimestamps(string src, string dst)
    {
        string? parent = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var fi = new FileInfo(src);
        DateTime createdUtc = fi.CreationTimeUtc;
        DateTime modifiedUtc = fi.LastWriteTimeUtc;

        RetryIo(() => File.Copy(src, dst, overwrite: true));
        RetryIo(() =>
        {
            File.SetCreationTimeUtc(dst, createdUtc);
            File.SetLastWriteTimeUtc(dst, modifiedUtc);
        });
    }

    internal static void CopyDirectoryPreservingTimestamps(string srcDir, string dstDir)
    {
        string fullSrc = Path.GetFullPath(srcDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullDst = Path.GetFullPath(dstDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(fullSrc)) return;

        var dirs = new List<(string Src, string Dst, DateTime MtimeUtc)>
        {
            (fullSrc, fullDst, Directory.GetLastWriteTimeUtc(fullSrc))
        };
        var files = new List<(string Src, string Dst)>();

        var stack = new Stack<string>();
        stack.Push(fullSrc);
        int prefixLen = fullSrc.Length;

        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            foreach (string sub in Directory.EnumerateDirectories(cur))
            {
                string rel = sub[prefixLen..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string dstSub = Path.Combine(fullDst, rel);
                dirs.Add((sub, dstSub, Directory.GetLastWriteTimeUtc(sub)));
                stack.Push(sub);
            }
            foreach (string file in Directory.EnumerateFiles(cur))
            {
                string rel = file[prefixLen..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                files.Add((file, Path.Combine(fullDst, rel)));
            }
        }

        foreach (var d in dirs)
            Directory.CreateDirectory(d.Dst);

        if (files.Count >= 16)
        {
            int dop = Math.Clamp(Environment.ProcessorCount, 2, 8);
            Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, i =>
            {
                CopyFilePreservingTimestamps(files[i].Src, files[i].Dst);
            });
        }
        else
        {
            foreach (var (s, d) in files)
                CopyFilePreservingTimestamps(s, d);
        }

        // Restore directory mtimes deepest-first so creating child entries doesn't clobber them.
        for (int i = dirs.Count - 1; i >= 0; i--)
        {
            try { Directory.SetLastWriteTimeUtc(dirs[i].Dst, dirs[i].MtimeUtc); } catch { }
        }
    }

    internal static DatasetManifest CloneDatasetToTemp(string sourceScaleRoot, DatasetManifest sourceManifest, string targetCloneRoot)
    {
        CopyDirectoryPreservingTimestamps(sourceScaleRoot, targetCloneRoot);

        string selfDir = Path.Combine(targetCloneRoot, "self");
        string geminiDir = Path.Combine(targetCloneRoot, "gemini");
        string appDataAgy = Path.Combine(targetCloneRoot, "app");
        string appDataGemini = Path.Combine(targetCloneRoot, "old");
        string localUpdater = Path.Combine(targetCloneRoot, "updater");
        string installedExe = Path.Combine(targetCloneRoot, "client", "Antigravity.exe");

        var cloned = new DatasetManifest
        {
            Scale = sourceManifest.Scale,
            GeneratorVersion = sourceManifest.GeneratorVersion,
            Seed = sourceManifest.Seed,
            CreatedUtc = sourceManifest.CreatedUtc,
            SelfDir = selfDir,
            GeminiDir = geminiDir,
            AppDataAgy = appDataAgy,
            AppDataGemini = appDataGemini,
            LocalUpdater = localUpdater,
            InstalledExe = installedExe,
            ActiveRootIds = [.. sourceManifest.ActiveRootIds],
            MissingRootIds = [.. sourceManifest.MissingRootIds],
            MutableIds = [.. sourceManifest.MutableIds],
            WalTouchIds = [.. sourceManifest.WalTouchIds],
            Type22Ids = [.. sourceManifest.Type22Ids]
        };
        File.WriteAllText(Path.Combine(targetCloneRoot, "manifest.json"), JsonSerializer.Serialize(cloned), Encoding.UTF8);
        return cloned;
    }

    internal static void RetryIo(Action action, int maxAttempts = 6)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts)
            {
                if (attempt >= 2)
                {
                    SqliteConnection.ClearAllPools();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                Thread.Sleep(25 * attempt);
            }
        }
    }
}

/// <summary>
/// Disk-backed snapshot/restore guard for mutating PerfBench scenarios.
/// Stores backups in Path.GetTempPath() so worker PeakWorkingSet64 is unaffected
/// and base --data-dir files remain 100% byte-for-byte and timestamp identical after every scenario.
/// </summary>
internal sealed class DatasetFileSnapshotGuard : IDisposable
{
    private readonly record struct FileBackupEntry(
        string OriginalPath,
        string? BackupPath,
        bool Existed,
        DateTime CreationTimeUtc,
        DateTime LastWriteTimeUtc);

    private readonly record struct DirBackupEntry(
        string OriginalDir,
        string BackupDir,
        bool Existed,
        DateTime LastWriteTimeUtc);

    private readonly string _stagingRoot;
    private readonly List<FileBackupEntry> _files = [];
    private readonly HashSet<string> _trackedFilePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DirBackupEntry> _dirs = [];
    private readonly List<(string DirPath, DateTime LastWriteTimeUtc)> _dirTimestamps = [];
    private int _fileCounter;
    private int _dirCounter;
    private bool _disposed;

    public DatasetFileSnapshotGuard()
    {
        _stagingRoot = Path.Combine(Path.GetTempPath(), $"agc-snap-{Guid.NewGuid():N}"[..17]);
        Directory.CreateDirectory(_stagingRoot);
    }

    public void SnapshotDirectory(string dirPath)
    {
        string full = Path.GetFullPath(dirPath);
        int idx = Interlocked.Increment(ref _dirCounter);
        string bakDir = Path.Combine(_stagingRoot, $"d{idx}");
        bool existed = Directory.Exists(full);
        DateTime mtime = existed ? Directory.GetLastWriteTimeUtc(full) : default;
        if (existed)
            DatasetGenerator.CopyDirectoryPreservingTimestamps(full, bakDir);
        _dirs.Add(new DirBackupEntry(full, bakDir, existed, mtime));
    }

    public void SnapshotDirectoryTimestamp(string dirPath)
    {
        string full = Path.GetFullPath(dirPath);
        if (Directory.Exists(full))
            _dirTimestamps.Add((full, Directory.GetLastWriteTimeUtc(full)));
    }

    public void SnapshotFiles(IEnumerable<string> paths)
    {
        var toCapture = new List<string>();
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full = Path.GetFullPath(raw);
            if (_trackedFilePaths.Add(full))
                toCapture.Add(full);
        }

        if (toCapture.Count == 0) return;

        var captured = new FileBackupEntry[toCapture.Count];
        int baseIdx = Interlocked.Add(ref _fileCounter, toCapture.Count) - toCapture.Count;

        void CaptureOne(int i)
        {
            string full = toCapture[i];
            if (File.Exists(full))
            {
                var fi = new FileInfo(full);
                string bakPath = Path.Combine(_stagingRoot, $"f{baseIdx + i}.bak");
                DatasetGenerator.RetryIo(() => File.Copy(full, bakPath, overwrite: true));
                captured[i] = new FileBackupEntry(full, bakPath, Existed: true, fi.CreationTimeUtc, fi.LastWriteTimeUtc);
            }
            else
            {
                captured[i] = new FileBackupEntry(full, BackupPath: null, Existed: false, default, default);
            }
        }

        if (toCapture.Count >= 16)
        {
            int dop = Math.Clamp(Environment.ProcessorCount, 2, 8);
            Parallel.For(0, toCapture.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, CaptureOne);
        }
        else
        {
            for (int i = 0; i < toCapture.Count; i++)
                CaptureOne(i);
        }

        _files.AddRange(captured);
    }

    public void SnapshotSqliteWithSidecars(string dbPath)
    {
        SnapshotFiles([dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal"]);
    }

    public void RestoreAll()
    {
        SqliteConnection.ClearAllPools();

        // 1. Restore individual files (and delete newly created sidecars/files that didn't exist before)
        if (_files.Count > 0)
        {
            void RestoreOne(int i)
            {
                var entry = _files[i];
                if (!entry.Existed)
                {
                    if (File.Exists(entry.OriginalPath))
                        DatasetGenerator.RetryIo(() => File.Delete(entry.OriginalPath));
                    return;
                }

                string? parent = Path.GetDirectoryName(entry.OriginalPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                DatasetGenerator.RetryIo(() => File.Copy(entry.BackupPath!, entry.OriginalPath, overwrite: true));
                DatasetGenerator.RetryIo(() =>
                {
                    File.SetCreationTimeUtc(entry.OriginalPath, entry.CreationTimeUtc);
                    File.SetLastWriteTimeUtc(entry.OriginalPath, entry.LastWriteTimeUtc);
                });
            }

            if (_files.Count >= 16)
            {
                int dop = Math.Clamp(Environment.ProcessorCount, 2, 8);
                Parallel.For(0, _files.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, RestoreOne);
            }
            else
            {
                for (int i = 0; i < _files.Count; i++)
                    RestoreOne(i);
            }
        }

        // 2. Restore snapshotted directories (such as self/)
        foreach (var d in _dirs)
        {
            if (Directory.Exists(d.OriginalDir))
                DatasetGenerator.RetryIo(() => Directory.Delete(d.OriginalDir, recursive: true));

            if (d.Existed)
            {
                DatasetGenerator.CopyDirectoryPreservingTimestamps(d.BackupDir, d.OriginalDir);
                try { Directory.SetLastWriteTimeUtc(d.OriginalDir, d.LastWriteTimeUtc); } catch { }
            }
        }

        // 3. Restore tracked parent directory timestamps
        for (int i = _dirTimestamps.Count - 1; i >= 0; i--)
        {
            var (dirPath, mtime) = _dirTimestamps[i];
            if (Directory.Exists(dirPath))
            {
                try { Directory.SetLastWriteTimeUtc(dirPath, mtime); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            RestoreAll();
        }
        finally
        {
            try
            {
                if (Directory.Exists(_stagingRoot))
                    Directory.Delete(_stagingRoot, recursive: true);
            }
            catch { }
        }
    }
}
