using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AntigravityCleaner.Perf;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

public sealed partial class CleanerEngine
{
    // Implemented only in FaultSuite. Both declaration and call are erased in app builds.
    partial void OnSummaryCommitted();
    // Only implemented by the isolated release checks. No production callouts.
    partial void OnBeforeFileAction(bool recycle);
    partial void OnBeforeIndexCommit();

    private static readonly Regex TmpProjectsRegex = new(@"^projects\.json\.[0-9a-fA-F-]+\.tmp$", PlatformPaths.RegexCase | RegexOptions.Compiled);

    public string SelfDir { get; }
    public string GeminiDir { get; }
    public ClientProfile Profile { get; }
    private bool IsCli => Profile == ClientProfile.AgyCli;
    public string PeerDataDir { get; }
    public string HubPath => Path.Combine(AgyDir, IsCli ? "jetbox_summaries_proto.pb" : "agyhub_summaries_proto.pb");
    private string BackupPrefix => IsCli ? "cli_conversation_summaries_" : "conversation_summaries_";
    private string CliLogDir => Path.Combine(AgyDir, "log");
    public string AgyDir { get; }
    public string AppDataAgy { get; }
    public string AppDataGemini { get; }
    public string LocalUpdater { get; }

    public string BrainDir => Path.Combine(AgyDir, "brain");
    public string ConvDir => Path.Combine(AgyDir, "conversations");
    public string AnnotDir => Path.Combine(AgyDir, "annotations");
    public string ChapterTitlesDir => Path.Combine(AgyDir, "chapter_titles");
    public string WorktreesDir => Path.Combine(AgyDir, "worktrees");
    public string DaemonDir => Path.Combine(AgyDir, "daemon");
    public string PresenceDir => Path.Combine(AgyDir, "presence");
    public string CrashesDir => Path.Combine(AgyDir, "crashes");
    public string GlobalScratchDir => Path.Combine(AgyDir, "scratch");
    public string SidecarDir => Path.Combine(AgyDir, "sidecar_data");
    public string BrowserRecDir => Path.Combine(AgyDir, "browser_recordings");
    public string SummariesDbPath => Path.Combine(AgyDir, "conversation_summaries.db");
    public string KeepFilePath => Path.Combine(SelfDir, "keep_ids.txt");

    public SafeDeleter Deleter { get; }
    internal string? InstalledClientExeOverride { get; set; }
    internal Func<string, Version?>? TestVersionReader { get; set; }
    private readonly string _currentConvId;
    private readonly object _keepLock = new();
    private readonly ParseCache _parseCache;
    private volatile ScanSnapshot? _lastSnapshot;

    private readonly record struct FileEntryRef(string Path, long Size, long LastWriteFileTime, int SortOrder = 0);
    private readonly record struct PresenceFileEntry(string Path, string Stem, long Size, DateTime MtimeUtc);
    private readonly record struct DaemonFileEntry(string Path, long Size, DateTime MtimeUtc, bool HasPid, int Pid, bool ParseFailed);
    private readonly record struct WorktreeEntry(string Cid, string Path, long Size, int Files, bool Empty);
    internal const long MaxManifestContentHashBytes = 8L * 1024 * 1024;
    private readonly record struct SizedPathEntry(string Path, string Name, bool IsDirectory, long Size, int Files, string? ManifestHash = null, long LastWriteFileTime = 0);
    private readonly record struct CacheDirEntry(string Path, string Desc, long Size, int Files, bool RequiresOffline, string? ManifestHash = null);

    private sealed class SqliteLoadResult
    {
        public Dictionary<string, ConvRecord> Records { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ParentLinks { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FtsUuids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ParentRowIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FtsArchived { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasRawSummary { get; set; }
        public bool UsedSnapshot { get; set; }
        public long FreelistBytes { get; set; }
        public bool DbExists { get; set; }
        public bool DbLoadFailed { get; set; }
        public string DbLoadError { get; set; } = "";
        public bool HasUnverifiedIndexedRefs { get; set; }
        public string UnverifiedIndexedRefsError { get; set; } = "";
    }

    private sealed class ScanSnapshot
    {
        public required HashSet<string> PeerActiveIds { get; init; }
        public bool PeerReadLimited { get; init; }
        public required List<string> RunningProcesses { get; init; }
        public required HashSet<int> AlivePids { get; init; }
        public required bool UsedSnapshot { get; init; }
        public required bool SummariesDbExists { get; init; }
        public required bool HasRawSummary { get; init; }
        public required bool DbLoadFailed { get; init; }
        public required string DbLoadError { get; init; }
        public required bool HasUnverifiedIndexedRefs { get; init; }
        public required string UnverifiedIndexedRefsError { get; init; }
        public required long FreelistBytes { get; init; }
        public required Dictionary<string, ConvRecord> Records { get; init; }
        public required Dictionary<string, DateTimeOffset?> ParsedLastModifiedUtc { get; init; }
        public required Dictionary<string, string> ParentLinks { get; init; }
        public required Dictionary<string, List<string>> ChildrenOf { get; init; }
        public required HashSet<string> FtsUuids { get; init; }
        public required List<string> AllKnownSorted { get; init; }

        public required HubIndex Hub { get; init; }
        public required HashSet<string> UnsafeIds { get; init; }
        public required HashSet<string> DiskDbUuids { get; init; }
        public required Dictionary<string, List<FileEntryRef>> ConvFilesByCid { get; init; }
        public required Dictionary<string, List<FileEntryRef>> AnnotFilesByCid { get; init; }
        public required Dictionary<string, List<FileEntryRef>> ChapterFilesByCid { get; init; }
        public required HashSet<string> BrowserRecIds { get; init; }
        public required List<PresenceFileEntry> PresenceFiles { get; init; }
        public required Dictionary<string, FileEntryRef> PresenceLockByCid { get; init; }

        public required HashSet<string> DiskBrainUuids { get; init; }
        public required Dictionary<string, BrainDirStats> BrainStatsByCid { get; init; }

        public required Dictionary<string, WorktreeEntry> WorktreeByCid { get; init; }
        public required List<DaemonFileEntry> DaemonEntries { get; init; }
        public required List<FileEntryRef> CrashFiles { get; init; }
        public required List<FileEntryRef> TmpProjectFiles { get; init; }

        public required bool ScannedUpdater { get; init; }
        public required List<SizedPathEntry> UpdaterEntries { get; init; }
        public required bool ScannedLegacy { get; init; }
        public required bool LegacyExists { get; init; }
        public required long LegacyBytes { get; init; }
        public required int LegacyFiles { get; init; }
        public required DateTime LegacyNewestUtc { get; init; }
        public string? LegacyManifestHash { get; init; }
        public required bool ScannedCaches { get; init; }
        public required List<CacheDirEntry> CacheEntries { get; init; }
        public required List<SizedPathEntry> GlobalScratchEntries { get; init; }
    }

    internal CleanerEngine CreateCliEngine() =>
        new(SelfDir, GeminiDir, AppDataAgy, AppDataGemini, LocalUpdater, ClientProfile.AgyCli);

    public CleanerEngine(string? selfDirOverride = null, string? geminiDirOverride = null,
        string? appDataAgyOverride = null, string? appDataGeminiOverride = null, string? localUpdaterOverride = null,
        ClientProfile profile = ClientProfile.Desktop)
    {
        Profile = profile;
        SelfDir = selfDirOverride
                  ?? Path.GetDirectoryName(Environment.ProcessPath)
                  ?? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        string home = OperatingSystem.IsLinux() ? PlatformPaths.Home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = OperatingSystem.IsLinux() ? PlatformPaths.Xdg("XDG_CONFIG_HOME", ".config")
            : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        GeminiDir = geminiDirOverride ?? Path.Combine(home, ".gemini");
        AgyDir = Path.Combine(GeminiDir, IsCli ? "antigravity-cli" : "antigravity");
        PeerDataDir = Path.Combine(GeminiDir, IsCli ? "antigravity" : "antigravity-cli");
        AppDataAgy = appDataAgyOverride ?? Path.Combine(appData, "Antigravity");
        AppDataGemini = appDataGeminiOverride ?? Path.Combine(appData, "gemini");
        LocalUpdater = localUpdaterOverride ?? (OperatingSystem.IsLinux() ? ""
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "antigravity-updater"));
        _currentConvId = (Environment.GetEnvironmentVariable("ANTIGRAVITY_CONVERSATION_ID") ?? "").Trim();
        _parseCache = new ParseCache(SelfDir, IsCli ? "file_parse_cache_cli.json" : "file_parse_cache.json");

        string[] descendantRoots =
        [
            BrainDir,
            ConvDir,
            AnnotDir,
            WorktreesDir,
            PresenceDir,
            CrashesDir,
            .. IsCli ? new[] { CliLogDir } : new[] { DaemonDir, GlobalScratchDir, LocalUpdater }
        ];

        string[] exactRoots = IsCli ? [] :
        [
            AppDataGemini,
            Path.Combine(AppDataAgy, "Cache"),
            Path.Combine(AppDataAgy, "Code Cache"),
            Path.Combine(AppDataAgy, "GPUCache"),
            Path.Combine(AppDataAgy, "GrShaderCache"),
            Path.Combine(AppDataAgy, "ShaderCache"),
            Path.Combine(AppDataAgy, "DawnWebGPUCache"),
            Path.Combine(AppDataAgy, "DawnGraphiteCache"),
            Path.Combine(AppDataAgy, "GPUPersistentCache"),
            Path.Combine(AppDataAgy, "Shared Dictionary"),
            Path.Combine(AppDataAgy, "logs")
        ];

        string[] protectedPaths =
        [
            SelfDir,
            SidecarDir,
            BrowserRecDir,
            ChapterTitlesDir,
            Path.Combine(GeminiDir, "config"),
            PeerDataDir,
            Path.Combine(AgyDir, "conversations_precompact"),
            .. IsCli ? new[] { AppDataAgy, AppDataGemini, LocalUpdater } : Array.Empty<string>(),
            Path.Combine(AgyDir, "cache"),
            Path.Combine(AgyDir, "plugin_data"),
            Path.Combine(AgyDir, "plugin_cli_shims"),
            Path.Combine(AgyDir, "builtin"),
            Path.Combine(AgyDir, "mcp"),
            Path.Combine(AgyDir, "bin"),
            Path.Combine(AgyDir, "lib"),
            Path.Combine(AgyDir, "persistent_terminals"),
            Path.Combine(AgyDir, "knowledge"),
            Path.Combine(AgyDir, "implicit"),
            Path.Combine(AgyDir, "context_state"),
            Path.Combine(AgyDir, "agyhub_summaries_proto.pb"),
            Path.Combine(AgyDir, "jetbox_summaries_proto.pb"),
            Path.Combine(AgyDir, "antigravity_state.pbtxt"),
            Path.Combine(AgyDir, "installation_id"),
            Path.Combine(BrainDir, "tempmediaStorage"),
            SummariesDbPath
        ];

        Deleter = new SafeDeleter(
            descendantRoots.Where(p => p.Length != 0),
            exactRoots,
            protectedPaths.Where(p => p.Length != 0),
            IsCli ? null : GeminiDir,
            IsCli ? [] : [Path.Combine(AppDataAgy, "Partitions")]);
    }

    public static List<string> DetectRunningAntigravity(ClientProfile profile = ClientProfile.Desktop)
        => FastProcess.Snapshot(profile).AntigravityProcesses;

    public static (long Bytes, int Files, DateTime NewestUtc) FastDirStats(string path)
        => FastFs.GetStats(path, allowParallelFanOut: true);

    private static double AgeDaysFromUtc(DateTime utc, DateTime nowUtc)
        => utc <= new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc) ? 0.0 : Math.Max(0.0, (nowUtc - utc).TotalDays);

    private static DateTimeOffset? TryParseIsoTimestamp(string ts)
    {
        if (string.IsNullOrWhiteSpace(ts)) return null;
        ReadOnlySpan<char> span = ts.AsSpan().Trim();
        if (TryFastParseIsoTimestamp(span, out var fast))
            return fast.Year < 2000 ? null : fast;

        int len = span.Length;
        Span<char> buf = len <= 128 ? stackalloc char[len] : new char[len];
        int w = 0;
        int fracDigits = -1;
        for (int i = 0; i < len; i++)
        {
            char c = span[i];
            if (c == ' ') c = 'T';
            if (fracDigits >= 0)
            {
                if (c >= '0' && c <= '9')
                {
                    if (fracDigits < 6)
                        buf[w++] = c;
                    fracDigits++;
                    continue;
                }
                fracDigits = -1;
            }
            else if (c == '.')
            {
                fracDigits = 0;
            }
            buf[w++] = c;
        }
        if (DateTimeOffset.TryParse(buf[..w], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.Year < 2000 ? null : dto;
        return null;
    }

    private static bool TryFastParseIsoTimestamp(ReadOnlySpan<char> s, out DateTimeOffset result)
    {
        result = default;
        if (s.Length < 19) return false;
        if (s[4] != '-' || s[7] != '-' || (s[10] != 'T' && s[10] != 't' && s[10] != ' ')
            || s[13] != ':' || s[16] != ':')
            return false;
        if (!TryParseDigits(s.Slice(0, 4), out int year)
            || !TryParseDigits(s.Slice(5, 2), out int month)
            || !TryParseDigits(s.Slice(8, 2), out int day)
            || !TryParseDigits(s.Slice(11, 2), out int hour)
            || !TryParseDigits(s.Slice(14, 2), out int minute)
            || !TryParseDigits(s.Slice(17, 2), out int second))
            return false;
        if (month is < 1 or > 12 || hour > 23 || minute > 59 || second > 59) return false;
        if (year < 1 || year > 9999 || day < 1 || day > DateTime.DaysInMonth(year, month)) return false;

        int pos = 19;
        long subTicks = 0;
        if (pos < s.Length && s[pos] == '.')
        {
            pos++;
            int fracStart = pos;
            long scale = 1_000_000;
            while (pos < s.Length && (uint)(s[pos] - '0') <= 9)
            {
                int count = pos - fracStart;
                if (count < 6)
                {
                    subTicks += (s[pos] - '0') * scale;
                    scale /= 10;
                }
                pos++;
            }
            if (pos == fracStart) return false;
        }

        TimeSpan offset = TimeSpan.Zero;
        if (pos < s.Length)
        {
            char tz = s[pos];
            if ((tz == 'Z' || tz == 'z') && pos + 1 == s.Length)
            {
                offset = TimeSpan.Zero;
            }
            else if (tz == '+' || tz == '-')
            {
                int rem = s.Length - pos - 1;
                if (rem == 5 && s[pos + 3] == ':'
                    && TryParseDigits(s.Slice(pos + 1, 2), out int oh)
                    && TryParseDigits(s.Slice(pos + 4, 2), out int om)
                    && oh <= 14 && om <= 59 && !(oh == 14 && om > 0))
                {
                    int mins = oh * 60 + om;
                    offset = TimeSpan.FromMinutes(tz == '-' ? -mins : mins);
                }
                else
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        try
        {
            var dt = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified).AddTicks(subTicks);
            result = new DateTimeOffset(dt, offset);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseDigits(ReadOnlySpan<char> chars, out int value)
    {
        value = 0;
        for (int i = 0; i < chars.Length; i++)
        {
            uint d = (uint)(chars[i] - '0');
            if (d > 9) return false;
            value = value * 10 + (int)d;
        }
        return true;
    }

    public List<string> GetKeepPrefixes()
    {
        lock (_keepLock)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!SafeDeleter.TryAttributes(KeepFilePath, out _)) return list;
            try
            {
                foreach (var line in File.ReadLines(KeepFilePath, Encoding.UTF8))
                {
                    string trimmed = line.Split('#', 2)[0].Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                        list.Add(trimmed);
                }
            }
            catch (Exception ex)
            {
                throw new IOException("无法完整读取 keep_ids.txt，已停止扫描以保护白名单。", ex);
            }
            return list;
        }
    }

    public bool IsConvWhitelisted(string convId)
    {
        if (string.IsNullOrWhiteSpace(convId)) return false;
        return IsWhitelisted(convId.Trim(), GetKeepPrefixes());
    }

    private void WriteKeepList(IEnumerable<string> lines)
    {
        string temp = KeepFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(temp, lines, new UTF8Encoding(false));
            File.Move(temp, KeepFilePath, overwrite: true);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    public bool IsSelfDirWritable()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(SelfDir) || !Directory.Exists(SelfDir)) return false;
            string probe = Path.Combine(SelfDir, $".agc-probe-{Guid.NewGuid():N}.tmp");
            using var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public bool AddToKeepList(string convId, string? comment = null)
    {
        if (string.IsNullOrWhiteSpace(convId)) return false;
        string id = convId.Trim().ToLowerInvariant();
        if (id.Contains('\r') || id.Contains('\n')) return false;

        lock (_keepLock)
        {
            try
            {
                var existing = new List<string>();
                bool fileExists = File.Exists(KeepFilePath);
                if (fileExists)
                {
                    existing.AddRange(File.ReadAllLines(KeepFilePath, Encoding.UTF8));
                    foreach (var line in existing)
                    {
                        string prefix = line.Split('#', 2)[0].Trim();
                        if (!string.IsNullOrEmpty(prefix)
                            && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                else
                {
                    Directory.CreateDirectory(SelfDir);
                    existing.Add("# 例外白名单：每行写一个不想被清理的会话 UUID 或前 8 位前缀（# 后为注释）");
                }

                string cleanComment = string.IsNullOrWhiteSpace(comment)
                    ? ""
                    : comment.Replace("\r", " ").Replace("\n", " ").Trim();
                if (cleanComment.Length > 80) cleanComment = cleanComment[..80];

                string entry = string.IsNullOrEmpty(cleanComment) ? id : $"{id}  # {cleanComment}";
                existing.Add(entry);
                WriteKeepList(existing);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool RemoveFromKeepList(string convId)
    {
        if (string.IsNullOrWhiteSpace(convId)) return false;
        string id = convId.Trim();

        lock (_keepLock)
        {
            if (!File.Exists(KeepFilePath)) return false;
            try
            {
                var lines = File.ReadAllLines(KeepFilePath, Encoding.UTF8);
                var kept = new List<string>(lines.Length);
                bool removedAny = false;

                foreach (var line in lines)
                {
                    string prefix = line.Split('#', 2)[0].Trim();
                    bool matches = !string.IsNullOrEmpty(prefix)
                                   && (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                       || prefix.Equals(id, StringComparison.OrdinalIgnoreCase)
                                       || (id.Length >= 8 && prefix.StartsWith(id, StringComparison.OrdinalIgnoreCase)));
                    if (matches)
                    {
                        removedAny = true;
                        continue;
                    }
                    kept.Add(line);
                }

                if (!removedAny) return false;
                WriteKeepList(kept);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    // Removal from the explicit rule list means precisely the rule shown, never adjacent or shorter prefix rules.
    internal bool RemoveExactReviewKeepRule(string rule)
    {
        if (string.IsNullOrWhiteSpace(rule)) return false;
        lock (_keepLock)
        {
            try
            {
                string[] all = File.ReadAllLines(KeepFilePath, Encoding.UTF8);
                var keep = all.Where(line => !line.Split('#', 2)[0].Trim().Equals(rule, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (all.Length == keep.Length) return false;
                WriteKeepList(keep);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    private static bool IsWhitelisted(string cid, List<string> keepPrefixes)
    {
        for (int i = 0; i < keepPrefixes.Count; i++)
        {
            if (cid.StartsWith(keepPrefixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal readonly struct WhitelistMatcher
    {
        private readonly HashSet<string>? _exact;
        private readonly string[]? _prefixes;

        public bool IsEmpty => _exact == null && (_prefixes == null || _prefixes.Length == 0);

        public WhitelistMatcher(IReadOnlyCollection<string> keepPrefixes)
        {
            if (keepPrefixes.Count == 0)
            {
                _exact = null;
                _prefixes = null;
                return;
            }
            HashSet<string>? exact = null;
            List<string>? prefixes = null;
            foreach (var p in keepPrefixes)
            {
                if (ParseCache.IsUuid(p.AsSpan()))
                    (exact ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(p);
                else
                    (prefixes ??= []).Add(p);
            }
            _exact = exact;
            _prefixes = prefixes?.ToArray();
        }

        public bool IsMatch(string cid)
        {
            if (_exact != null)
            {
                if (cid.Length == 36)
                {
                    if (_exact.Contains(cid)) return true;
                }
                else
                {
                    foreach (var ex in _exact)
                    {
                        if (cid.StartsWith(ex, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            var p = _prefixes;
            if (p != null)
            {
                for (int i = 0; i < p.Length; i++)
                {
                    if (cid.StartsWith(p[i], StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }
    }

    private SqliteLoadResult LoadSqliteStateOnly(bool forExecution = false)
    {
        var state = new SqliteLoadResult();
        try
        {
            SafeDeleter.CheckAncestors(SummariesDbPath);
            if (!SafeDeleter.TryAttributes(SummariesDbPath, out _))
            {
                if (IsCli && !SafeDeleter.TryAttributes(SummariesDbPath + "-wal", out _)
                    && !SafeDeleter.TryAttributes(SummariesDbPath + "-journal", out _)) return state;
                throw new IOException("找不到或无法访问 conversation_summaries.db，请确认数据目录后重新扫描。");
            }
            state.DbExists = true;
            // A read-only SQLite open in WAL mode can still create sidecar files.
            // Use immutable only for a stable, checkpointed database with no journal.
            bool Checkpointed()
            {
                bool checkpointed = true;
                foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
                {
                    string path = SummariesDbPath + suffix;
                    if (!SafeDeleter.TryAttributes(path, out var flags)) continue;
                    if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw new IOException("汇总库附属文件异常");
                    if (suffix != "-shm") checkpointed = false;
                }
                return checkpointed;
            }
            var info = new FileInfo(SummariesDbPath);
            var stamp = (info.Length, info.LastWriteTimeUtc);
            bool immutable = Checkpointed();
            if (!immutable && forExecution) IndexSnapshot.ValidateWal(SummariesDbPath);
            using var copy = !immutable && !forExecution ? IndexSnapshot.Capture(SummariesDbPath) : null;
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = immutable ? SafeDeleter.ToImmutableSqliteUri(SummariesDbPath) : copy?.Database ?? SummariesDbPath,
                Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5
            };
            using var conn = new SqliteConnection(csb.ToString());
            conn.Open();

            using (var policy = conn.CreateCommand())
            {
                policy.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;";
                policy.ExecuteNonQuery();
            }
            // mmap and in-memory temporary storage are optional optimizations.
            try
            {
                using var pragmaCmd = conn.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA mmap_size=67108864; PRAGMA temp_store=MEMORY;";
                pragmaCmd.ExecuteNonQuery();
            }
            catch { }

            if (copy != null)
            {
                using var check = conn.CreateCommand();
                check.CommandText = "PRAGMA quick_check(1)";
                if (check.ExecuteScalar() as string != "ok") throw new InvalidDataException("汇总库快照完整性检查失败");
                state.UsedSnapshot = true;
            }
            using var readTx = conn.BeginTransaction(deferred: true);
            ReadIndex(conn, readTx, state);
            if (immutable)
            {
                info.Refresh();
                if (!Checkpointed() || stamp != (info.Length, info.LastWriteTimeUtc))
                    throw new IOException("汇总库正在变化，请稍后重试");
            }

            try
            {
                using var c1 = conn.CreateCommand();
                c1.Transaction = readTx;
                c1.CommandText = "PRAGMA freelist_count";
                long fc = Convert.ToInt64(c1.ExecuteScalar() ?? 0);
                using var c2 = conn.CreateCommand();
                c2.Transaction = readTx;
                c2.CommandText = "PRAGMA page_size";
                long ps = Convert.ToInt64(c2.ExecuteScalar() ?? 4096);
                state.FreelistBytes = fc * ps;
            }
            catch { }
        }
        catch (Exception ex)
        {
            // NEVER silently swallow DB failure: clear partial DB state and lock DB-dependent deletions.
            state.Records.Clear();
            state.ParentLinks.Clear();
            state.ParentRowIds.Clear();
            state.FtsUuids.Clear();
            state.FtsArchived.Clear();
            state.FreelistBytes = 0;
            state.DbLoadFailed = true;
            state.DbLoadError = ex.Message;
        }

        return state;
    }

    private static void ReadIndex(SqliteConnection conn, SqliteTransaction readTx, SqliteLoadResult state)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = readTx;
            cmd.CommandText = "SELECT name FROM pragma_table_info('conversation_summaries')";
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var info = cmd.ExecuteReader())
                while (info.Read()) columns.Add(info.GetString(0));
            string lastInput = columns.Contains("last_user_input_time") ? "last_user_input_time" : "NULL";
            bool hasRaw = state.HasRawSummary = columns.Contains("raw_summary");
            string raw = hasRaw
                ? $"CASE WHEN typeof(raw_summary)='blob' AND length(raw_summary) BETWEEN 1 AND {ConversationMetadata.MaxBytes} THEN raw_summary END"
                : "NULL";
            cmd.CommandText = $"""
                SELECT conversation_id, parent_conversation_id, nesting_depth,
                       agent_name, title, status, not_fully_idle, killed,
                       source, last_modified_time, {lastInput}, {raw}
                FROM conversation_summaries
                """;
            using var rdr = cmd.ExecuteReader();
            Span<byte> summarySha = stackalloc byte[32];
            while (rdr.Read())
            {
                string cid = rdr.IsDBNull(0) ? "" : rdr.GetString(0);
                if (string.IsNullOrEmpty(cid)) throw new InvalidDataException("会话 ID 为空");
                string pid = rdr.IsDBNull(1) ? "" : rdr.GetString(1);
                var rec = new ConvRecord
                {
                    ConvId = cid,
                    ParentId = pid,
                    NestingDepth = rdr.IsDBNull(2) ? -1 : checked((int)rdr.GetInt64(2)),
                    AgentName = (rdr.IsDBNull(3) ? "" : rdr.GetString(3)).Trim(),
                    Title = rdr.IsDBNull(4) ? "" : rdr.GetString(4),
                    Status = rdr.IsDBNull(5) ? "" : rdr.GetString(5),
                    NotFullyIdle = rdr.IsDBNull(6) ? hasRaw : rdr.GetInt64(6) != 0,
                    Killed = !rdr.IsDBNull(7) && rdr.GetInt64(7) != 0,
                    Source = rdr.IsDBNull(8) ? "" : rdr.GetString(8),
                    LastModified = rdr.IsDBNull(9) ? "" : rdr.GetValue(9)?.ToString() ?? "",
                    LastInput = rdr.IsDBNull(10) ? "" : rdr.GetValue(10)?.ToString() ?? "",
                    InSummaries = true
                };
                if (hasRaw)
                {
                    if (rdr.IsDBNull(11) || rdr[11] is not byte[] summary ||
                        !ConversationMetadata.TryRead(summary, true, out var relation))
                        rec.RelationError = "元数据无法核实";
                    else
                    {
                        rec.Relation = relation;
                        SHA256.HashData(summary, summarySha);
                        rec.SummaryHash = Convert.ToHexString(summarySha);
                        if (!ConversationMetadata.TryReadArchive(summary, out bool archived))
                            rec.RelationError = "归档状态无法核实";
                        rec.Archived = archived;
                    }
                }
                if (!state.Records.TryAdd(cid, rec)) throw new InvalidDataException("重复的会话 ID");
                if (!string.IsNullOrEmpty(pid))
                    state.ParentLinks[cid] = pid;
            }
        }

        if (HasTable(conn, readTx, "conversation_parents"))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = readTx;
            cmd.CommandText = "SELECT conversation_id, parent_id FROM conversation_parents";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                string cid = rdr.GetString(0);
                state.ParentRowIds.Add(cid);
                if (rdr.IsDBNull(1)) continue;
                string pid = rdr.GetString(1);
                if (string.IsNullOrWhiteSpace(pid)) continue;
                if (state.ParentLinks.TryGetValue(cid, out var prior) && !prior.Equals(pid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("父子关系冲突，保留全部会话。");
                state.ParentLinks[cid] = pid;
                if (!state.Records.TryGetValue(cid, out var rec))
                {
                    state.Records[cid] = new ConvRecord { ConvId = cid, ParentId = pid, NestingDepth = 1 };
                }
                else if (string.IsNullOrEmpty(rec.ParentId))
                {
                    rec.ParentId = pid;
                }
            }
        }

        LinkMetadata(state);

        if (HasTable(conn, readTx, "conversations_fts"))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = readTx;
            cmd.CommandText = "SELECT DISTINCT conversation_id, archived FROM conversations_fts";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                string cid = rdr.GetString(0);
                state.FtsUuids.Add(cid);
                if (!rdr.IsDBNull(1) && rdr.GetInt64(1) != 0)
                    state.FtsArchived.Add(cid);
            }
        }
    }

    private static long ConvDiskSize(string cid, ScanSnapshot snap)
    {
        long sz = 0;
        if (snap.ConvFilesByCid.TryGetValue(cid, out var convFiles))
        {
            for (int i = 0; i < convFiles.Count; i++)
                sz += convFiles[i].Size;
        }
        if (snap.BrainStatsByCid.TryGetValue(cid, out var brainStats))
            sz += brainStats.TotalBytes;
        if (snap.AnnotFilesByCid.TryGetValue(cid, out var annotations))
            foreach (var entry in annotations) sz += entry.Size;
        if (snap.ChapterFilesByCid.TryGetValue(cid, out var chapters))
            foreach (var entry in chapters) sz += entry.Size;
        if (snap.PresenceLockByCid.TryGetValue(cid, out var presence)) sz += presence.Size;
        if (snap.WorktreeByCid.TryGetValue(cid, out var worktree)) sz += worktree.Size;
        return sz;
    }

    private static string Short8(string s) => s.Length <= 8 ? s : s[..8];

    private void AddConvDeletionActions(ScanResult res, ScanSnapshot snap, string cid, CleanupCategory cat, string reason)
    {
        if (!res.DbLoadFailed && snap.Records.ContainsKey(cid))
            res.TargetConvIdsForDb.Add(cid);

        if (snap.ConvFilesByCid.TryGetValue(cid, out var convFiles))
        {
            for (int i = 0; i < convFiles.Count; i++)
            {
                var cf = convFiles[i];
                res.Actions.Add(new CleanupAction
                {
                    Category = cat,
                    Kind = ActionKind.File,
                    TargetPath = cf.Path,
                    SizeBytes = cf.Size,
                    LastWriteFileTime = cf.LastWriteFileTime,
                    FileCount = 1,
                    Reason = reason,
                    ConvId = cid,
                    RequiresOffline = true
                });
            }
        }

        if (snap.DiskBrainUuids.Contains(cid))
        {
            snap.BrainStatsByCid.TryGetValue(cid, out var bs);
            res.Actions.Add(new CleanupAction
            {
                Category = cat,
                Kind = ActionKind.Directory,
                TargetPath = Path.Combine(BrainDir, cid),
                SizeBytes = bs.TotalBytes,
                FileCount = bs.TotalFiles,
                Reason = $"{reason} (brain工作区)",
                ConvId = cid,
                RequiresOffline = true
            });
        }

        if (snap.WorktreeByCid.TryGetValue(cid, out var wt))
        {
            res.Actions.Add(new CleanupAction
            {
                Category = cat,
                Kind = ActionKind.Directory,
                TargetPath = wt.Path,
                SizeBytes = wt.Size,
                FileCount = wt.Files,
                Reason = $"{reason} (worktree)",
                ConvId = cid,
                RequiresOffline = true
            });
        }

        if (snap.AnnotFilesByCid.TryGetValue(cid, out var annotFiles))
        {
            for (int i = 0; i < annotFiles.Count; i++)
            {
                var af = annotFiles[i];
                res.Actions.Add(new CleanupAction
                {
                    Category = cat,
                    Kind = ActionKind.File,
                    TargetPath = af.Path,
                    SizeBytes = af.Size,
                    LastWriteFileTime = af.LastWriteFileTime,
                    FileCount = 1,
                    Reason = $"{reason} (annotation)",
                    ConvId = cid,
                    RequiresOffline = true
                });
            }
        }

        if (snap.PresenceLockByCid.TryGetValue(cid, out var plock))
        {
            res.Actions.Add(new CleanupAction
            {
                Category = cat,
                Kind = ActionKind.File,
                TargetPath = plock.Path,
                SizeBytes = plock.Size,
                LastWriteFileTime = plock.LastWriteFileTime,
                FileCount = 1,
                Reason = $"{reason} (presence锁)",
                ConvId = cid,
                RequiresOffline = true
            });
        }
    }

    /// <summary>
    /// Performs a genuine fresh disk scan every time, parallelizing Win32 process snapshot, SQLite read,
    /// single-pass directory indexing and parallel directory and metadata checks.
    /// </summary>
    public ScanResult Scan(CleanupOptions opts) => ScanCore(opts, bypassParseCache: false,
        persistHistory: !opts.DryRunCli && !opts.ApplyCli);

    internal ScanResult ScanUncached(CleanupOptions opts, bool persistHistory = false)
        => ScanCore(opts, bypassParseCache: true, persistHistory: persistHistory);

    internal ScanResult ScanColdForBenchmark(CleanupOptions opts) => ScanCore(opts, bypassParseCache: true);

    internal void InvalidateSnapshot() => _lastSnapshot = null;

    // Changing filters or the idle threshold reuses the last validated graph.
    // Apply always builds an independent, uncached graph.
    public ScanResult? ReevaluateFromSnapshot(CleanupOptions opts)
    {
        var snap = _lastSnapshot;
        if (snap == null) return null;

        if ((opts.IncludeUpdater && !snap.ScannedUpdater)
            || (opts.IncludeLegacy && !snap.ScannedLegacy)
            || (opts.IncludeCaches && !snap.ScannedCaches))
        {
            return null;
        }

        var sw = Stopwatch.StartNew();
        var keepPrefixes = GetKeepPrefixes();
        var result = EvaluateSnapshot(snap, opts, keepPrefixes);
        ObserveRoots(snap, result, persist: false);
        sw.Stop();

        double ms = sw.Elapsed.TotalMilliseconds;
        result.ScanDurationMs = ms;
        result.Timings.ProcessMs = 0;
        result.Timings.DbMs = 0;
        result.Timings.FsMs = 0;
        result.Timings.RelationMs = 0;
        result.Timings.TotalMs = ms;
        result.Timings.FromMemorySnapshot = true;
        return result;
    }

    private (HashSet<string> Ids, bool Limited) ReadPeerActiveIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!SafeDeleter.TryAttributes(PeerDataDir, out _)) return (ids, false);
        }
        catch (Exception ex) when (IsVerificationFailure(ex)) { return (ids, true); }
        bool limited = false;
        void Add(string? text)
        {
            if (Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty) ids.Add(id.ToString("D"));
        }
        void Read(string name, Action<string> collect)
        {
            string path = Path.Combine(PeerDataDir, name);
            try
            {
                SafeDeleter.CheckAncestors(path);
                if (SafeDeleter.TryAttributes(path, out _)) collect(path);
            }
            catch (Exception ex) when (IsVerificationFailure(ex) || ex is JsonException) { limited = true; }
        }
        Read("conversations", path =>
        {
            foreach (var file in FastFs.ListDirectory(path, includeDirs: false, requireComplete: true))
                if (file.Name.EndsWith(".db", PlatformPaths.PathComparison)) Add(file.Name[..^3]);
        });
        Read("brain", path =>
        {
            foreach (var dir in FastFs.ListDirectory(path, includeFiles: false, requireComplete: true))
                if (ParseCache.IsUuid(dir.Name) && (dir.IsReparsePoint || !FastFs.VerifiedEmpty(dir.FullPath))) Add(dir.Name);
        });
        Read("conversation_summaries.db", path =>
        {
            // Never create peer sidecars. Consult a live WAL only with its shared index present.
            SafeDeleter.CheckAncestors(path + "-wal");
            SafeDeleter.CheckAncestors(path + "-shm");
            bool wal = FastFs.TryGetPathInfoStrict(path + "-wal", out var info) && info.Size > 0;
            bool live = wal && File.Exists(path + "-shm");
            if (wal && !live) limited = true;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = live ? path : SafeDeleter.ToImmutableSqliteUri(path),
                Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT name FROM pragma_table_info('conversation_summaries')";
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var infoReader = cmd.ExecuteReader())
                while (infoReader.Read()) columns.Add(infoReader.GetString(0));

            var filters = new List<string>();
            if (columns.Contains("raw_summary")) filters.Add("raw_summary IS NOT NULL");
            if (columns.Contains("app_data_dir"))
            {
                // A peer can mirror this client's summaries without owning the conversation.
                filters.Add("(app_data_dir IS NULL OR app_data_dir = '' OR lower(app_data_dir) != @selfDir)");
                cmd.Parameters.AddWithValue("@selfDir", IsCli ? "antigravity-cli" : "antigravity");
            }
            cmd.CommandText = "SELECT conversation_id FROM conversation_summaries";
            if (filters.Count > 0) cmd.CommandText += " WHERE " + string.Join(" AND ", filters);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) Add(reader[0] as string);
        });
        Read(Path.Combine("cache", "last_conversations.json"), path =>
        {
            ReadOnlySpan<byte> data = File.ReadAllBytes(path);
            if (data.StartsWith(Encoding.UTF8.Preamble)) data = data[Encoding.UTF8.Preamble.Length..];
            var json = new Utf8JsonReader(data);
            while (json.Read())
                if (json.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) Add(json.GetString());
        });
        return (ids, limited);
    }

    private ScanResult ScanCore(CleanupOptions opts, bool bypassParseCache, bool persistHistory = false, bool forExecution = false)
    {
        static ReadOnlySpan<char> SessionStem(string name)
        {
            int dot = name.IndexOf('.');
            return dot < 0 ? name.AsSpan() : name.AsSpan(0, dot);
        }

        var totalSw = Stopwatch.StartNew();
        double processMs = 0;
        double dbMs = 0;
        double fsPhase1Ms = 0;
        double fsPhase2Ms = 0;

        int scanGen = 0;

        // ==================== PHASE A: CONCURRENT PROCESS + SQLITE + SINGLE-PASS INDEX ====================
        var procTask = Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var ps = FastProcess.Snapshot(Profile);
            if (TestRunningProcesses != null)
                ps = new ProcessSnapshot(new List<string>(TestRunningProcesses()), ps.AlivePids);
            sw.Stop();
            processMs = sw.Elapsed.TotalMilliseconds;
            return ps;
        });

        var dbTask = Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var st = LoadSqliteStateOnly(forExecution);
            sw.Stop();
            dbMs = sw.Elapsed.TotalMilliseconds;
            return st;
        });

        var hubTask = Task.Run(() =>
        {
            HubIndex h = new();
            string? hErr = null;
            try { h = HubIndex.Read(HubPath, shared: !forExecution); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                hErr = "辅助索引无法核对，已保留会话。" + ex.Message;
            }
            return (Hub: h, Error: hErr);
        });

        var peerTask = Task.Run(ReadPeerActiveIds);

        var fsIndexTask = Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            if (bypassParseCache)
                _parseCache.ClearInMemory();
            var keepPrefixes = GetKeepPrefixes();

            List<FastEntry> convEntries = [];
            List<FastEntry> annotEntries = [];
            List<FastEntry> chapterEntries = [];
            List<FastEntry> browserRecEntries = [];
            List<FastEntry> presenceEntries = [];
            List<FastEntry> brainEntries = [];
            List<FastEntry> worktreeEntries = [];
            List<FastEntry> daemonEntriesRaw = [];
            List<FastEntry> crashEntries = [];
            List<FastEntry> geminiEntries = [];
            List<FastEntry> updaterEntriesRaw = [];
            List<FastEntry> globalScratchRaw = [];
            List<FastEntry> partitionDirs = [];

            var unsafeEntries = new ConcurrentBag<string>();
            var errors = new ConcurrentBag<string>();
            List<FastEntry> SessionEntries(string path, bool directories)
            {
                try
                {
                    SafeDeleter.CheckAncestors(path);
                    var entries = FastFs.ListDirectory(path, requireComplete: true);
                    entries.RemoveAll(e =>
                    {
                        var id = SessionStem(e.Name);
                        if (!ParseCache.IsUuid(id)) return true;
                        if (KnownSessionEntry(path, directories, e.Name[id.Length..], e.IsDirectory, e.IsReparsePoint))
                            return false;
                        unsafeEntries.Add(id.ToString());
                        return true;
                    });
                    return entries;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    errors.Add(Path.GetFileName(path));
                    return [];
                }
            }

            List<FastEntry> EnumerateBrowserRecordings()
            {
                try
                {
                    SafeDeleter.CheckAncestors(BrowserRecDir);
                    var entries = FastFs.ListDirectory(BrowserRecDir, requireComplete: true);
                    foreach (var e in entries)
                    {
                        if (!e.IsReparsePoint) continue;
                        var id = SessionStem(e.Name);
                        if (ParseCache.IsUuid(id)) unsafeEntries.Add(id.ToString());
                    }
                    return entries;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    errors.Add(Path.GetFileName(BrowserRecDir));
                    return [];
                }
            }

            Parallel.Invoke(
                new ParallelOptions { MaxDegreeOfParallelism = FastFs.OptimalConcurrency },
                () => scanGen = _parseCache.BeginScanGeneration(),
                () => convEntries = SessionEntries(ConvDir, false),
                () => annotEntries = SessionEntries(AnnotDir, false),
                () => chapterEntries = SessionEntries(ChapterTitlesDir, false),
                () => browserRecEntries = EnumerateBrowserRecordings(),
                () => presenceEntries = SessionEntries(PresenceDir, false),
                () => brainEntries = SessionEntries(BrainDir, true),
                () => worktreeEntries = SessionEntries(WorktreesDir, true),
                () => daemonEntriesRaw = IsCli ? [] : FastFs.ListDirectory(DaemonDir, includeDirs: false),
                () => crashEntries = FastFs.ListDirectory(CrashesDir, includeDirs: false),
                () => geminiEntries = IsCli ? [] : FastFs.ListDirectory(GeminiDir, includeDirs: false),
                () => updaterEntriesRaw = !IsCli && opts.IncludeUpdater && LocalUpdater.Length != 0 ? FastFs.ListDirectory(LocalUpdater) : [],
                () => globalScratchRaw = IsCli ? [] : FastFs.ListDirectory(GlobalScratchDir),
                () => partitionDirs = !IsCli && opts.IncludeCaches ? FastFs.ListDirectory(Path.Combine(AppDataAgy, "Partitions"), includeFiles: false) : []
            );

            // Parse annotations/*.pbtxt in parallel using ParseCache
            var annotParsed = new (string Stem, string FileName, PbtxtFlags Flags)[annotEntries.Count];
            var annotToParse = new List<(int Index, FastEntry Entry, string Stem)>(annotEntries.Count);
            var annotFilesByCid = new Dictionary<string, List<FileEntryRef>>(annotEntries.Count, StringComparer.OrdinalIgnoreCase);

            // Sort annotEntries for deterministic merge order across multi-file stems
            annotEntries.Sort((a, b) => PlatformPaths.PathComparer.Compare(a.Name, b.Name));
            for (int i = 0; i < annotEntries.Count; i++)
            {
                var e = annotEntries[i];
                int dot = e.Name.IndexOf('.');
                if (dot > 0)
                {
                    string prefix = e.Name[..dot];
                    if (!annotFilesByCid.TryGetValue(prefix, out var lst))
                    {
                        lst = new List<FileEntryRef>(2);
                        annotFilesByCid[prefix] = lst;
                    }
                    lst.Add(new FileEntryRef(e.FullPath, e.Size, e.LastWriteFileTime));

                    if (ParseCache.IsUuid(prefix.AsSpan()))
                        annotToParse.Add((i, e, prefix));
                }
            }

            if (annotToParse.Count >= 8)
            {
                Parallel.For(0, annotToParse.Count, new ParallelOptions { MaxDegreeOfParallelism = FastFs.OptimalConcurrency }, k =>
                {
                    var (idx, entry, stem) = annotToParse[k];
                    try
                    {
                        var flags = _parseCache.ParseAndCachePbtxt(entry.FullPath, entry.Size, entry.LastWriteUtcTicks, scanGen, bypassParseCache);
                        annotParsed[idx] = (stem, entry.Name, flags);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        unsafeEntries.Add(stem);
                    }
                });
            }
            else
            {
                for (int k = 0; k < annotToParse.Count; k++)
                {
                    var (idx, entry, stem) = annotToParse[k];
                    try
                    {
                        var flags = _parseCache.ParseAndCachePbtxt(entry.FullPath, entry.Size, entry.LastWriteUtcTicks, scanGen, bypassParseCache);
                        annotParsed[idx] = (stem, entry.Name, flags);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        unsafeEntries.Add(stem);
                    }
                }
            }

            // Parse daemon files (typically 0-10 small JSON files)
            var daemonEntries = new List<DaemonFileEntry>(daemonEntriesRaw.Count);
            for (int i = 0; i < daemonEntriesRaw.Count; i++)
            {
                var de = daemonEntriesRaw[i];
                bool hasPid = false;
                int pid = 0;
                bool parseFailed = false;
                try
                {
                    using var fs = new FileStream(de.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(fs);
                    if (doc.RootElement.TryGetProperty("pid", out var pp))
                    {
                        pid = pp.GetInt32();
                        hasPid = true;
                    }
                }
                catch
                {
                    parseFailed = true;
                }
                daemonEntries.Add(new DaemonFileEntry(de.FullPath, de.Size, de.LastWriteTimeUtc, hasPid, pid, parseFailed));
            }

            sw.Stop();
            fsPhase1Ms = sw.Elapsed.TotalMilliseconds;

            return (
                unsafeEntries, errors,
                keepPrefixes,
                convEntries,
                annotParsed,
                annotFilesByCid,
                chapterEntries,
                browserRecEntries,
                presenceEntries,
                brainEntries,
                worktreeEntries,
                daemonEntries,
                crashEntries,
                geminiEntries,
                updaterEntriesRaw,
                globalScratchRaw,
                partitionDirs
            );
        });

        Task.WhenAll(procTask, dbTask, fsIndexTask, hubTask).GetAwaiter().GetResult();

        var procSnap = procTask.Result;
        if (procSnap.AntigravityProcesses.Count == 0 && ClientLocked())
            procSnap.AntigravityProcesses.Add("客户端占用或无法核实");
        var dbState = dbTask.Result;
        var fsIdx = fsIndexTask.Result;

        if (!fsIdx.errors.IsEmpty)
        {
            dbState.DbLoadFailed = true;
            dbState.DbLoadError = $"会话目录无法完整读取，已保留会话（{string.Join("、", fsIdx.errors.Order())}）。";
        }

        // An empty, newly recreated index cannot prove that every local session is orphaned.
        if (!IsCli && !dbState.DbLoadFailed && !dbState.Records.Values.Any(r => r.InSummaries)
            && (fsIdx.convEntries.Count > 0 || fsIdx.brainEntries.Count > 0 || fsIdx.worktreeEntries.Count > 0))
        {
            dbState.DbLoadFailed = true;
            dbState.DbLoadError = "汇总表为空，但存在本地会话数据。请先检查反重力索引。";
        }

        // ==================== MERGE PHASE A STATE ====================
        var records = dbState.Records;
        var parentLinks = dbState.ParentLinks;
        var ftsUuids = dbState.FtsUuids;

        
        for (int i = 0; i < fsIdx.annotParsed.Length; i++)
        {
            var item = fsIdx.annotParsed[i];
            if (string.IsNullOrEmpty(item.Stem)) continue;

            if (!records.TryGetValue(item.Stem, out var rec))
            {
                rec = new ConvRecord { ConvId = item.Stem };
                records[item.Stem] = rec;
            }
            if (item.Flags.ArchivedTrue) rec.Archived = true;
            if (item.Flags.PinnedTrue) rec.Pinned = true;
            if (item.Flags.StarredTrue) rec.Starred = true;
            if (string.IsNullOrEmpty(rec.Title) && !string.IsNullOrEmpty(item.Flags.Title))
                rec.Title = item.Flags.Title;

        }

        // Divergent archive signals are resolved in favor of preservation.
        foreach (var cid in dbState.FtsArchived)
        {
            if (!records.TryGetValue(cid, out var rec))
            {
                rec = new ConvRecord { ConvId = cid };
                records[cid] = rec;
            }
            rec.Archived = true;
        }

        var parsedLastModified = new Dictionary<string, DateTimeOffset?>(records.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (cid, rec) in records)
        {
            if (!string.IsNullOrEmpty(rec.LastModified))
                parsedLastModified[cid] = TryParseIsoTimestamp(rec.LastModified);
        }

        // Index ConvDir files (.db, .db-wal, .db-shm) in ONE pass
        int estimatedDatabases = Math.Min(records.Count, fsIdx.convEntries.Count);
        var diskDbUuids = new HashSet<string>(estimatedDatabases, StringComparer.OrdinalIgnoreCase);
        var convFilesByCid = new Dictionary<string, List<FileEntryRef>>(estimatedDatabases, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < fsIdx.convEntries.Count; i++)
        {
            var e = fsIdx.convEntries[i];
            string name = e.Name;
            int extOrder = -1;
            string? stem = null;

            if (name.EndsWith(".db", PlatformPaths.PathComparison))
            {
                extOrder = 0;
                stem = name[..^3];
                if (ParseCache.IsUuid(stem.AsSpan()))
                {
                    diskDbUuids.Add(stem);
                }
            }
            else if (name.EndsWith(".db-wal", PlatformPaths.PathComparison))
            {
                extOrder = 1;
                stem = name[..^7];
            }
            else if (name.EndsWith(".db-shm", PlatformPaths.PathComparison))
            {
                extOrder = 2;
                stem = name[..^7];
            }

            if (stem != null && stem.Length > 0)
            {
                if (!convFilesByCid.TryGetValue(stem, out var lst))
                {
                    lst = new List<FileEntryRef>(3);
                    convFilesByCid[stem] = lst;
                }
                lst.Add(new FileEntryRef(e.FullPath, e.Size, e.LastWriteFileTime, extOrder));
            }
        }
        foreach (var lst in convFilesByCid.Values)
        {
            if (lst.Count > 1)
                lst.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));
        }

        // Index PresenceDir
        var presenceFiles = new List<PresenceFileEntry>(fsIdx.presenceEntries.Count);
        var presenceLockByCid = new Dictionary<string, FileEntryRef>(fsIdx.presenceEntries.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < fsIdx.presenceEntries.Count; i++)
        {
            var e = fsIdx.presenceEntries[i];
            string stem = Path.GetFileNameWithoutExtension(e.Name);
            presenceFiles.Add(new PresenceFileEntry(e.FullPath, stem, e.Size, e.LastWriteTimeUtc));
            if (e.Name.EndsWith(".lock", PlatformPaths.PathComparison))
                presenceLockByCid[stem] = new FileEntryRef(e.FullPath, e.Size, e.LastWriteFileTime);
        }

        // Index BrainDir (keep FastEntry for zero-redundant-stat Phase B walk)
        var diskBrainUuids = new HashSet<string>(fsIdx.brainEntries.Count, StringComparer.OrdinalIgnoreCase);
        var brainUuidEntries = new List<FastEntry>(fsIdx.brainEntries.Count);
        for (int i = 0; i < fsIdx.brainEntries.Count; i++)
        {
            var e = fsIdx.brainEntries[i];
            if (ParseCache.IsUuid(e.Name.AsSpan()))
            {
                diskBrainUuids.Add(e.Name);
                brainUuidEntries.Add(e);
            }
        }
        brainUuidEntries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        var verificationTimer = Stopwatch.StartNew();
        var (indexedRefs, hasUnverifiedIndexedRefs) = VerifyRelations(dbState, diskDbUuids, convFilesByCid, fsIdx.unsafeEntries, scanGen, bypassParseCache);
        verificationTimer.Stop();
        if (hasUnverifiedIndexedRefs)
        {
            dbState.HasUnverifiedIndexedRefs = true;
            dbState.UnverifiedIndexedRefsError = "部分在册会话库的外部引用无法核实（存在未合并写入、身份不符或格式异常），已保守暂停会话清理。";
        }

        // Build childrenOf & allKnownSorted
        var childrenOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cid, pid) in parentLinks)
        {
            if (!childrenOf.TryGetValue(pid, out var list))
            {
                list = new List<string>(4);
                childrenOf[pid] = list;
            }
            list.Add(cid);
        }

        // Index chapter_titles/*.pb and browser_recordings (single-node protection for recordings; no false root->child cascade)
        var chapterFilesByCid = new Dictionary<string, List<FileEntryRef>>(fsIdx.chapterEntries.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < fsIdx.chapterEntries.Count; i++)
        {
            var e = fsIdx.chapterEntries[i];
            string id = e.Name[..^3];
            if (!chapterFilesByCid.TryGetValue(id, out var lst))
            {
                lst = new List<FileEntryRef>(1);
                chapterFilesByCid[id] = lst;
            }
            lst.Add(new FileEntryRef(e.FullPath, e.Size, e.LastWriteFileTime));
        }

        var browserRecIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < fsIdx.browserRecEntries.Count; i++)
        {
            var e = fsIdx.browserRecEntries[i];
            var id = SessionStem(e.Name);
            if (ParseCache.IsUuid(id)) browserRecIds.Add(id.ToString());
        }

        var allKnownSet = new HashSet<string>(records.Count + diskDbUuids.Count + diskBrainUuids.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var k in records.Keys) allKnownSet.Add(k);
        foreach (var k in diskDbUuids) allKnownSet.Add(k);
        foreach (var k in diskBrainUuids) allKnownSet.Add(k);
        foreach (var we in fsIdx.worktreeEntries) allKnownSet.Add(we.Name);
        foreach (var k in presenceLockByCid.Keys) allKnownSet.Add(k);
        foreach (var k in chapterFilesByCid.Keys) allKnownSet.Add(k);
        foreach (var k in browserRecIds) allKnownSet.Add(k);
        var unsafeIds = fsIdx.unsafeEntries.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Preserve 3.5.0 subtree protection for conversations with chapter_titles or browser_recordings until product signoff.
        unsafeIds.UnionWith(chapterFilesByCid.Keys);
        unsafeIds.UnionWith(browserRecIds);
        unsafeIds.UnionWith(dbState.ParentRowIds.Where(id => !records.ContainsKey(id)));
        // Apply trusted in-index type-4 external references (protecting referenced children/workflows and missing roots
        // without treating a referenced live root as a whole-DB failure).
        foreach (var referenced in indexedRefs)
        {
            if (!records.ContainsKey(referenced) || parentLinks.ContainsKey(referenced))
                unsafeIds.Add(referenced);
        }
        // A known external reference vetoes deletion or an "absent root" classification.
        // It does not change the stored parent graph or invalidate a normal live root.
        if (!dbState.DbLoadFailed)
        {
            var refCandidates = new List<string>();
            foreach (var id in diskDbUuids)
            {
                if (!records.TryGetValue(id, out var candidate) || !candidate.InSummaries)
                    refCandidates.Add(id);
            }
            if (refCandidates.Count > 0)
            {
                int refFail = 0;
                var extraUnsafe = new ConcurrentBag<string>();
                void CheckRef(string id)
                {
                    if (ReferenceAudit.TryRead(ConvDir, id) is not { } references)
                    {
                        Interlocked.Exchange(ref refFail, 1);
                        return;
                    }
                    foreach (var referenced in references)
                        if (!records.ContainsKey(referenced) || parentLinks.ContainsKey(referenced))
                            extraUnsafe.Add(referenced);
                }
                if (refCandidates.Count >= 4)
                    Parallel.ForEach(refCandidates, new ParallelOptions { MaxDegreeOfParallelism = FastFs.OptimalConcurrency }, CheckRef);
                else
                    foreach (var id in refCandidates) CheckRef(id);
                if (Volatile.Read(ref refFail) != 0)
                {
                    // The summaries layout does not prove that a detached DB is
                    // reference-free. Preserve the existing conservative lock and
                    // also surface the specific uncertainty to post-check callers.
                    dbState.HasUnverifiedIndexedRefs = true;
                    dbState.UnverifiedIndexedRefsError = "无摘要会话库的引用无法核实，已暂停会话清理。";
                    dbState.DbLoadFailed = true;
                    dbState.DbLoadError = dbState.UnverifiedIndexedRefsError;
                }
                foreach (var u in extraUnsafe) unsafeIds.Add(u);
            }
        }
        allKnownSet.UnionWith(unsafeIds);
        var allKnownSorted = allKnownSet.ToList();
        allKnownSorted.Sort(StringComparer.OrdinalIgnoreCase);

        // Crashes & Gemini tmp projects
        var crashFiles = new List<FileEntryRef>(fsIdx.crashEntries.Count);
        for (int i = 0; i < fsIdx.crashEntries.Count; i++)
            crashFiles.Add(new FileEntryRef(fsIdx.crashEntries[i].FullPath, fsIdx.crashEntries[i].Size, fsIdx.crashEntries[i].LastWriteFileTime));
        if (IsCli)
            foreach (var log in FastFs.ListDirectory(CliLogDir, includeDirs: false))
                if (!log.IsReparsePoint && log.Name.StartsWith("cli-", PlatformPaths.PathComparison)
                    && log.Name.EndsWith(".log", PlatformPaths.PathComparison))
                    crashFiles.Add(new(log.FullPath, log.Size, log.LastWriteFileTime));

        var tmpProjectFiles = new List<FileEntryRef>();
        for (int i = 0; i < fsIdx.geminiEntries.Count; i++)
        {
            var e = fsIdx.geminiEntries[i];
            if (!e.IsDirectory && !e.IsReparsePoint && TmpProjectsRegex.IsMatch(e.Name))
                tmpProjectFiles.Add(new FileEntryRef(e.FullPath, e.Size, e.LastWriteFileTime));
        }

        // Build cache candidate list (existence checked inside parallel walk)
        var cacheCandidates = new List<(string Path, string Desc, bool RequiresOffline)>();
        if (!IsCli && opts.IncludeCaches)
        {
            cacheCandidates.Add((Path.Combine(AppDataAgy, "Cache"), "Electron HTTP 缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "Code Cache"), "Electron JS 字节码缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "GPUCache"), "GPU 缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "GrShaderCache"), "Shader 缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "ShaderCache"), "Shader 缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "DawnWebGPUCache"), "WebGPU 缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "DawnGraphiteCache"), "Graphite 缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "GPUPersistentCache"), "GPU 持久缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "Shared Dictionary"), "HTTP 共享压缩字典缓存", true));
            cacheCandidates.Add((Path.Combine(AppDataAgy, "logs"), "客户端运行日志", true));

            string[] partSubs =
            [
                "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache",
                "DawnWebGPUCache", "DawnGraphiteCache", "GPUPersistentCache", "Shared Dictionary"
            ];
            for (int i = 0; i < fsIdx.partitionDirs.Count; i++)
            {
                var part = fsIdx.partitionDirs[i];
                for (int j = 0; j < partSubs.Length; j++)
                    cacheCandidates.Add((Path.Combine(part.FullPath, partSubs[j]), $"内置浏览器({part.Name})纯缓存/{partSubs[j]}", true));
            }

        }

        // GlobalScratch entries (exclude SelfDir upfront, sorted by path)
        string selfNorm = Path.GetFullPath(SelfDir).TrimEnd(Path.DirectorySeparatorChar);
        var globalScratchCandidates = new List<FastEntry>(fsIdx.globalScratchRaw.Count);
        for (int i = 0; i < fsIdx.globalScratchRaw.Count; i++)
        {
            var child = fsIdx.globalScratchRaw[i];
            string cNorm = Path.GetFullPath(child.FullPath).TrimEnd(Path.DirectorySeparatorChar);
            if (cNorm.Equals(selfNorm, PlatformPaths.PathComparison)
                || selfNorm.StartsWith(cNorm + Path.DirectorySeparatorChar, PlatformPaths.PathComparison))
                continue;
            globalScratchCandidates.Add(child);
        }
        globalScratchCandidates.Sort((a, b) => StringComparer.Ordinal.Compare(a.FullPath, b.FullPath));

        // ==================== PHASE B: CONCURRENT PARALLEL TREE WALKS ====================
        var brainStatsArr = new BrainDirStats[brainUuidEntries.Count];
        var worktreeStatsArr = new WorktreeEntry[fsIdx.worktreeEntries.Count];
        var updaterResultsArr = new SizedPathEntry[fsIdx.updaterEntriesRaw.Count];
        var cacheResultsArr = new CacheDirEntry[cacheCandidates.Count];
        var globalScratchResultsArr = new SizedPathEntry[globalScratchCandidates.Count];
        bool legacyExists = false;
        long legacyBytes = 0;
        int legacyFiles = 0;
        DateTime legacyNewestUtc = DateTime.MinValue;
        string? legacyManifestHash = null;

        // Build unified worklist with potentially large trees (GlobalScratch, Legacy, Caches) FIRST to eliminate tail stalls
        var walkActions = new List<Action>(
            brainUuidEntries.Count + fsIdx.worktreeEntries.Count
            + fsIdx.updaterEntriesRaw.Count + cacheCandidates.Count + globalScratchCandidates.Count + 1);

        int estimatedDirWalks = brainUuidEntries.Count + fsIdx.worktreeEntries.Count + cacheCandidates.Count;
        bool allowInnerFanOut = estimatedDirWalks < 4;

        for (int i = 0; i < globalScratchCandidates.Count; i++)
        {
            int idx = i;
            var gs = globalScratchCandidates[idx];
            if (!gs.IsDirectory)
            {
                long sz = gs.IsReparsePoint ? 0 : gs.Size;
                int fc = gs.IsReparsePoint ? 0 : 1;
                string? fSha = !gs.IsReparsePoint && !opts.AutoMode && opts.CleanGlobalScratch && sz <= MaxManifestContentHashBytes
                    ? FastFs.ComputeFileSha256(gs.FullPath)
                    : null;
                globalScratchResultsArr[idx] = new SizedPathEntry(gs.FullPath, gs.Name, false, sz, fc, fSha, gs.LastWriteFileTime);
            }
            else
            {
                walkActions.Add(() =>
                {
                    if (!opts.AutoMode && opts.CleanGlobalScratch)
                    {
                        if (FastFs.CaptureDirManifest(gs.FullPath, includeFileContentHash: true,
                            out var mHash, out long b, out int f, out _, out bool hasUnsafe, MaxManifestContentHashBytes) && !hasUnsafe)
                        {
                            globalScratchResultsArr[idx] = new SizedPathEntry(gs.FullPath, gs.Name, true, b, f, mHash);
                        }
                        else
                        {
                            var (fb, ff, _) = FastFs.GetStatsFromEntry(gs, allowParallelFanOut: false);
                            globalScratchResultsArr[idx] = new SizedPathEntry(gs.FullPath, gs.Name, true, fb, ff, null);
                        }
                    }
                    else
                    {
                        var (b, f, _) = FastFs.GetStatsFromEntry(gs, allowParallelFanOut: true);
                        globalScratchResultsArr[idx] = new SizedPathEntry(gs.FullPath, gs.Name, true, b, f);
                    }
                });
            }
        }

        if (!IsCli && opts.IncludeLegacy && !opts.AutoMode)
        {
            walkActions.Add(() =>
            {
                if (FastFs.CaptureDirManifest(AppDataGemini, includeFileContentHash: true,
                    out var mHash, out long b, out int f, out var newest, out bool hasUnsafe, MaxManifestContentHashBytes) && !hasUnsafe)
                {
                    legacyExists = true;
                    legacyBytes = b;
                    legacyFiles = f;
                    legacyNewestUtc = newest;
                    legacyManifestHash = mHash;
                }
            });
        }

        for (int i = 0; i < cacheCandidates.Count; i++)
        {
            int idx = i;
            var cc = cacheCandidates[idx];
            walkActions.Add(() =>
            {
                if (FastFs.CaptureDirManifest(cc.Path, includeFileContentHash: true,
                    out var h, out long mb, out int mf, out _, out bool hasUnsafe, MaxManifestContentHashBytes,
                    checkHardLinks: false) && !hasUnsafe)
                {
                    if (mb > 0 || mf > 0)
                        cacheResultsArr[idx] = new CacheDirEntry(cc.Path, cc.Desc, mb, mf, cc.RequiresOffline, h);
                }
                else
                {
                    var (b, f, _) = FastFs.GetStats(cc.Path, allowParallelFanOut: false);
                    if (b > 0 || f > 0)
                        cacheResultsArr[idx] = new CacheDirEntry(cc.Path, cc.Desc, b, f, cc.RequiresOffline, null);
                }
            });
        }

        for (int i = 0; i < brainUuidEntries.Count; i++)
        {
            int idx = i;
            var be = brainUuidEntries[idx];
            walkActions.Add(() => brainStatsArr[idx] = FastFs.GetBrainDirStatsFromEntry(be, allowInnerFanOut));
        }

        for (int i = 0; i < fsIdx.worktreeEntries.Count; i++)
        {
            int idx = i;
            var we = fsIdx.worktreeEntries[idx];
            walkActions.Add(() =>
            {
                var (b, f, _) = FastFs.GetStatsFromEntry(we, allowInnerFanOut);
                worktreeStatsArr[idx] = new WorktreeEntry(we.Name, we.FullPath, b, f, f == 0 && FastFs.VerifiedEmpty(we.FullPath));
            });
        }

        DateTime updaterNowUtc = DateTime.UtcNow;
        for (int i = 0; i < fsIdx.updaterEntriesRaw.Count; i++)
        {
            int idx = i;
            var ue = fsIdx.updaterEntriesRaw[idx];
            if (ue.IsReparsePoint) continue;
            if (ue.IsDirectory)
            {
                walkActions.Add(() =>
                {
                    if (IsStalePendingUpdaterDir(ue, updaterNowUtc, out long pendingBytes, out int pendingFiles)
                        && FastFs.CaptureDirManifest(ue.FullPath, includeFileContentHash: true,
                            out var pendHash, out _, out _, out _, out bool hasUnsafe, MaxManifestContentHashBytes)
                        && !hasUnsafe)
                        updaterResultsArr[idx] = new SizedPathEntry(ue.FullPath, ue.Name, true, pendingBytes, pendingFiles, pendHash);
                });
                continue;
            }
            if ((updaterNowUtc - ue.LastWriteTimeUtc).TotalDays < 1
                || PlatformPaths.FoldCase(Path.GetExtension(ue.Name)) is not (".exe" or ".msi" or ".tmp" or ".blockmap" or ".nupkg"))
                continue;
            walkActions.Add(() =>
            {
                string ueExt = PlatformPaths.FoldCase(Path.GetExtension(ue.Name));
                if (ueExt is ".exe" or ".msi")
                {
                    string installedExe = InstalledClientExeOverride
                        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "Programs", "antigravity", "Antigravity.exe");
                    var pendingVer = ReadExeVersion(ue.FullPath);
                    if (pendingVer != null)
                    {
                        var installedVer = File.Exists(installedExe) ? ReadExeVersion(installedExe) : null;
                        if (installedVer == null || pendingVer > installedVer) return;
                    }
                }
                string? sha = ue.Size <= MaxManifestContentHashBytes ? FastFs.ComputeFileSha256(ue.FullPath) : null;
                updaterResultsArr[idx] = new SizedPathEntry(ue.FullPath, ue.Name, false, ue.Size, 1, sha, ue.LastWriteFileTime);
            });
        }

        var fsWalkTask = Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            int totalWalks = walkActions.Count;
            if (totalWalks > 0)
            {
                int workerCount = Math.Min(FastFs.OptimalConcurrency, totalWalks);
                int nextIdx = -1;
                Parallel.For(0, workerCount, new ParallelOptions { MaxDegreeOfParallelism = workerCount }, _ =>
                {
                    while (true)
                    {
                        int idx = Interlocked.Increment(ref nextIdx);
                        if (idx >= totalWalks) break;
                        walkActions[idx]();
                    }
                });
            }
            sw.Stop();
            fsPhase2Ms = sw.Elapsed.TotalMilliseconds;
        });

        fsWalkTask.GetAwaiter().GetResult();
        if (!bypassParseCache && !opts.DryRunCli)
            _parseCache.SaveIfDirty(scanGen, pruneStale: true);

        // Assemble immutable ScanSnapshot
        var brainStatsByCid = new Dictionary<string, BrainDirStats>(brainUuidEntries.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < brainUuidEntries.Count; i++)
        {
            brainStatsByCid[brainUuidEntries[i].Name] = brainStatsArr[i];
            if (brainStatsArr[i].HasErrorsOrReparse)
                unsafeIds.Add(brainUuidEntries[i].Name);
        }

        var worktreeByCid = new Dictionary<string, WorktreeEntry>(worktreeStatsArr.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < worktreeStatsArr.Length; i++)
        {
            var w = worktreeStatsArr[i];
            if (string.IsNullOrEmpty(w.Path)) continue;
            worktreeByCid[w.Cid] = w;
        }

        var cacheEntriesList = new List<CacheDirEntry>(cacheResultsArr.Length);
        for (int i = 0; i < cacheResultsArr.Length; i++)
        {
            if (!string.IsNullOrEmpty(cacheResultsArr[i].Path))
                cacheEntriesList.Add(cacheResultsArr[i]);
        }

        var (hub, hubErr) = hubTask.Result;
        if (hubErr != null)
        {
            dbState.DbLoadFailed = true;
            dbState.DbLoadError = hubErr;
        }
        else if (dbState.HasRawSummary && !hub.Exists)
        {
            foreach (var record in records.Values)
                if (parentLinks.ContainsKey(record.ConvId)) record.RelationError = "缺少辅助索引";
        }
        else if (hub.Exists)
        {
            foreach (var record in records.Values)
            {
                if (!record.InSummaries) continue;
                if (!parentLinks.ContainsKey(record.ConvId) && record.SummaryHash == null
                    && !hub.Contains(record.ConvId)) continue;
                if (hub.Markers.Contains(record.ConvId) || record.SummaryHash == null
                    || record.SummaryHash != hub.Summaries.GetValueOrDefault(record.ConvId))
                    record.RelationError = "辅助索引不一致";
            }
        }

        if (IsCli)
            foreach (var row in records.Values)
                if (row.Relation is { } link)
                {
                    if (diskBrainUuids.Contains(link.RootId) && !records.ContainsKey(link.RootId)) unsafeIds.Add(link.RootId);
                    if (link.ParentId != null && diskBrainUuids.Contains(link.ParentId) && !records.ContainsKey(link.ParentId)) unsafeIds.Add(link.ParentId);
                }
        var peer = peerTask.GetAwaiter().GetResult();
        var snapshot = new ScanSnapshot
        {
            PeerActiveIds = peer.Ids,
            PeerReadLimited = peer.Limited,
            Hub = hub,
            RunningProcesses = procSnap.AntigravityProcesses,
            AlivePids = procSnap.AlivePids,
            SummariesDbExists = dbState.DbExists,
            HasRawSummary = dbState.HasRawSummary,
            UsedSnapshot = dbState.UsedSnapshot,
            DbLoadFailed = dbState.DbLoadFailed,
            DbLoadError = dbState.DbLoadError,
            HasUnverifiedIndexedRefs = dbState.HasUnverifiedIndexedRefs,
            UnverifiedIndexedRefsError = dbState.UnverifiedIndexedRefsError,
            FreelistBytes = dbState.FreelistBytes,
            Records = records,
            ParsedLastModifiedUtc = parsedLastModified,
            ParentLinks = parentLinks,
            ChildrenOf = childrenOf,
            FtsUuids = ftsUuids,
            AllKnownSorted = allKnownSorted,
            UnsafeIds = unsafeIds,
            DiskDbUuids = diskDbUuids,
            ConvFilesByCid = convFilesByCid,
            AnnotFilesByCid = fsIdx.annotFilesByCid,
            ChapterFilesByCid = chapterFilesByCid,
            BrowserRecIds = browserRecIds,
            PresenceFiles = presenceFiles,
            PresenceLockByCid = presenceLockByCid,
            DiskBrainUuids = diskBrainUuids,
            BrainStatsByCid = brainStatsByCid,
            WorktreeByCid = worktreeByCid,
            DaemonEntries = fsIdx.daemonEntries,
            CrashFiles = crashFiles,
            TmpProjectFiles = tmpProjectFiles,
            ScannedUpdater = opts.IncludeUpdater,
            UpdaterEntries = updaterResultsArr.ToList(),
            ScannedLegacy = opts.IncludeLegacy && !opts.AutoMode,
            LegacyExists = legacyExists,
            LegacyBytes = legacyBytes,
            LegacyFiles = legacyFiles,
            LegacyNewestUtc = legacyNewestUtc,
            LegacyManifestHash = legacyManifestHash,
            ScannedCaches = opts.IncludeCaches,
            CacheEntries = cacheEntriesList,
            GlobalScratchEntries = globalScratchResultsArr.ToList()
        };

        _lastSnapshot = snapshot;

        var result = EvaluateSnapshot(snapshot, opts, fsIdx.keepPrefixes);
        if (forExecution && result.TargetConvIdsForDb.Count > 0) result.ConversationFiles = fsIdx.convEntries;
        ObserveRoots(snapshot, result, persistHistory);

        totalSw.Stop();
        double totalMs = totalSw.Elapsed.TotalMilliseconds;
        result.ScanDurationMs = totalMs;
        result.Timings.ProcessMs = processMs;
        result.Timings.DbMs = dbMs;
        result.Timings.FsMs = fsPhase1Ms + fsPhase2Ms;
        result.Timings.RelationMs = verificationTimer.Elapsed.TotalMilliseconds;
        result.Timings.TotalMs = totalMs;
        result.Timings.FromMemorySnapshot = false;
        return result;
    }

    private ScanResult EvaluateSnapshot(ScanSnapshot snap, CleanupOptions opts, List<string> keepPrefixes)
    {
        var result = new ScanResult { Profile = Profile, PeerReadLimited = snap.PeerReadLimited };
        result.Hub = snap.Hub;
        result.HasRawSummary = snap.HasRawSummary;
        result.Interrupted = SafeDeleter.TryAttributes(MarkerPath, out _);
        result.RunningProcesses.AddRange(snap.RunningProcesses);
        bool isRunning = result.IsAntigravityRunning;

        for (int i = 0; i < keepPrefixes.Count; i++)
            result.WhitelistedPrefixes.Add(keepPrefixes[i]);

        result.DbFreelistBytes = snap.FreelistBytes;
        result.DbLoadFailed = snap.DbLoadFailed;
        result.UsedIndexSnapshot = snap.UsedSnapshot;
        result.DbLoadError = snap.DbLoadError;
        result.HasUnverifiedIndexedRefs = snap.HasUnverifiedIndexedRefs;
        result.UnverifiedIndexedRefsError = snap.UnverifiedIndexedRefsError;

        DateTime nowUtc = DateTime.UtcNow;
        var protectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scheduledConvIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeUserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        EvaluateConversations(snap, opts, result, keepPrefixes, protectedIds, scheduledConvIds, activeUserIds, nowUtc);

        // Missing files, missing index rows and unknown workspace names are not deletion signals.
        if (opts.IncludeOrphans)
        {
            // A path can be reused by the client; approve an exact native identity.
            bool Witness(string path, long size, DateTime write, out ResidualFileWitness witness)
            {
                witness = default;
                try { SafeDeleter.CheckAncestors(path); }
                catch (Exception ex) when (IsVerificationFailure(ex)) { return false; }
                return FastFs.TryCaptureResidualWitness(path, out witness) && witness.Size == size
                    && FastFs.FileTimeToDateTimeUtc(witness.LastWriteFileTime) == write;
            }

            for (int i = 0; i < snap.DaemonEntries.Count; i++)
            {
                var de = snap.DaemonEntries[i];
                if (de.ParseFailed || !de.HasPid || de.Pid <= 0 || snap.AlivePids.Contains(de.Pid)) continue;
                if (!isRunning && (nowUtc - de.MtimeUtc).TotalMinutes >= 30 && Witness(de.Path, de.Size, de.MtimeUtc, out var proof))
                {
                    result.Actions.Add(new CleanupAction
                    {
                        Category = CleanupCategory.OrphansAndLocks,
                        Kind = ActionKind.File,
                        TargetPath = de.Path,
                        ApprovedResidual = proof,
                        SizeBytes = de.Size,
                        FileCount = 1,
                        Reason = "过期 daemon 残留文件",
                        RequiresOffline = true
                    });
                }
            }

            for (int i = 0; i < snap.PresenceFiles.Count; i++)
            {
                var pf = snap.PresenceFiles[i];
                if (snap.DbLoadFailed || protectedIds.Contains(pf.Stem) || scheduledConvIds.Contains(pf.Stem)) continue;
                if (isRunning || (nowUtc - pf.MtimeUtc).TotalMinutes < 30 || !ParseCache.IsUuid(pf.Stem.AsSpan()) || !pf.Path.EndsWith(".lock", PlatformPaths.PathComparison))
                    continue;
                if (!Witness(pf.Path, pf.Size, pf.MtimeUtc, out var proof)) continue;
                result.Actions.Add(new CleanupAction
                {
                    Category = CleanupCategory.OrphansAndLocks,
                    Kind = ActionKind.File,
                    TargetPath = pf.Path,
                    ApprovedResidual = proof,
                    SizeBytes = pf.Size,
                    FileCount = 1,
                    Reason = "过期 presence 锁文件",
                    RequiresOffline = true
                });
            }

            for (int i = 0; i < snap.CrashFiles.Count; i++)
            {
                var cf = snap.CrashFiles[i];
                bool cliLog = IsCli && PlatformPaths.PathComparer.Equals(Path.GetDirectoryName(cf.Path), CliLogDir);
                var age = nowUtc - DateTime.FromFileTimeUtc(cf.LastWriteFileTime);
                if (cliLog ? age.TotalDays < opts.IdleDays
                    : age.TotalMinutes < 30 || PlatformPaths.FoldCase(Path.GetExtension(cf.Path)) is not (".dmp" or ".log" or ".crash")) continue;
                if (!Witness(cf.Path, cf.Size, DateTime.FromFileTimeUtc(cf.LastWriteFileTime), out var proof)) continue;
                result.Actions.Add(new CleanupAction
                {
                    Category = CleanupCategory.OrphansAndLocks,
                    Kind = ActionKind.File,
                    TargetPath = cf.Path,
                    ApprovedResidual = proof,
                    SizeBytes = cf.Size,
                    FileCount = 1,
                    Reason = cliLog ? "过期 CLI 运行日志" : "崩溃日志",
                    RequiresOffline = false
                });
            }

            for (int i = 0; i < snap.TmpProjectFiles.Count; i++)
            {
                var tf = snap.TmpProjectFiles[i];
                if ((nowUtc - DateTime.FromFileTimeUtc(tf.LastWriteFileTime)).TotalMinutes < 30) continue;
                if (!Witness(tf.Path, tf.Size, DateTime.FromFileTimeUtc(tf.LastWriteFileTime), out var proof)) continue;
                result.Actions.Add(new CleanupAction
                {
                    Category = CleanupCategory.OrphansAndLocks,
                    Kind = ActionKind.File,
                    TargetPath = tf.Path,
                    ApprovedResidual = proof,
                    SizeBytes = tf.Size,
                    FileCount = 1,
                    Reason = "原子写入失败残留 .tmp",
                    RequiresOffline = true
                });
            }
        }

        // Category 4: Updater installers
        if (opts.IncludeUpdater)
        {
            for (int i = 0; i < snap.UpdaterEntries.Count; i++)
            {
                var u = snap.UpdaterEntries[i];
                if (u.Size > 0 || u.Files > 0)
                {
                    result.Actions.Add(new CleanupAction
                    {
                        Category = CleanupCategory.UpdaterInstallers,
                        Kind = u.IsDirectory ? ActionKind.Directory : ActionKind.File,
                        TargetPath = u.Path,
                        SizeBytes = u.Size,
                        FileCount = u.Files,
                        Reason = u.IsDirectory ? "已安装版本的过期更新缓存 (pending)" : "超过 24 小时的更新残留",
                        RequiresOffline = true,
                        DirManifestHash = u.IsDirectory ? u.ManifestHash : null,
                        FileContentSha256 = u.IsDirectory ? null : u.ManifestHash,
                        LastWriteFileTime = u.IsDirectory ? 0 : u.LastWriteFileTime
                    });
                }
            }
        }

        // Category 5: Legacy AppData\Roaming\gemini
        if (!opts.AutoMode && opts.IncludeLegacy && snap.LegacyExists && snap.LegacyManifestHash != null)
        {
            double ageDays = AgeDaysFromUtc(snap.LegacyNewestUtc, nowUtc);
            if (ageDays >= opts.LegacyDays && (snap.LegacyBytes > 0 || snap.LegacyFiles > 0))
            {
                result.Actions.Add(new CleanupAction
                {
                    Category = CleanupCategory.LegacyGeminiAppData,
                    Kind = ActionKind.Directory,
                    TargetPath = AppDataGemini,
                    SizeBytes = snap.LegacyBytes,
                    FileCount = snap.LegacyFiles,
                    Reason = OperatingSystem.IsLinux() ? $"旧版 gemini 目录（已 {ageDays:0.0} 天停更）" : $"旧版遗留 AppData\\Roaming\\gemini（已 {ageDays:0.0} 天停更）",
                    RequiresOffline = true,
                    DirManifestHash = snap.LegacyManifestHash
                });
            }
        }

        // Category 6: Safe Electron & Built-in Browser Caches
        if (opts.IncludeCaches)
        {
            for (int i = 0; i < snap.CacheEntries.Count; i++)
            {
                var ce = snap.CacheEntries[i];
                if (ce.Size > 0 || ce.Files > 0)
                {
                    result.Actions.Add(new CleanupAction
                    {
                        Category = CleanupCategory.SafeBrowserCaches,
                        Kind = ActionKind.Directory,
                        TargetPath = ce.Path,
                        SizeBytes = ce.Size,
                        FileCount = ce.Files,
                        Reason = ce.Desc,
                        RequiresOffline = ce.RequiresOffline,
                        DirManifestHash = ce.ManifestHash
                    });
                }
            }
        }

        // Category 7: SQLite index cleanup + VACUUM (locked out if DB load failed)
        if (opts.IncludeVacuum && !snap.DbLoadFailed && snap.SummariesDbExists)
        {
            int dbDelCount = result.TargetConvIdsForDb.Union(result.StaleDbRows, StringComparer.OrdinalIgnoreCase).Count();
            if (dbDelCount > 0)
            {
                result.Actions.Add(new CleanupAction
                {
                    Category = CleanupCategory.SqliteVacuum,
                    Kind = ActionKind.DbRows,
                    TargetPath = SummariesDbPath,
                    SizeBytes = 0,
                    FileCount = dbDelCount,
                    Reason = $"同步移除 {dbDelCount} 个会话的索引并压缩",
                    RequiresOffline = true
                });
            }
        }

        // Opt-in 8: Active top-level conversations' brain/<id>/scratch
        foreach (var cid in activeUserIds.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (protectedIds.Contains(cid)) continue;
            if (!snap.BrainStatsByCid.TryGetValue(cid, out var bs) || !bs.HasScratch) continue;
            result.OptInActiveScratchBytes += bs.ScratchBytes;
            result.OptInActiveScratchFiles += bs.ScratchFiles;
            if (!opts.AutoMode && opts.CleanActiveScratch && (bs.ScratchBytes > 0 || bs.ScratchFiles > 0))
            {
                string scratchPath = Path.Combine(BrainDir, cid, "scratch");
                if (FastFs.CaptureDirManifest(scratchPath, includeFileContentHash: true,
                    out var sHash, out long sb, out int sf, out _, out bool sUnsafe, MaxManifestContentHashBytes) && !sUnsafe && sHash != null)
                {
                    result.Actions.Add(new CleanupAction
                    {
                        Category = CleanupCategory.OptInActiveScratch,
                        Kind = ActionKind.Directory,
                        TargetPath = scratchPath,
                        SizeBytes = sb,
                        FileCount = sf,
                        Reason = $"未归档主会话({Short8(cid)})的 scratch 临时目录",
                        RequiresOffline = true,
                        DirManifestHash = sHash
                    });
                }
            }
        }

        // Opt-in 9: Top-level .gemini\antigravity\scratch (never SELF_DIR)
        for (int i = 0; i < snap.GlobalScratchEntries.Count; i++)
        {
            var gs = snap.GlobalScratchEntries[i];
            result.OptInGlobalScratchBytes += gs.Size;
            result.OptInGlobalScratchFiles += gs.Files;
            if (!opts.AutoMode && opts.CleanGlobalScratch && (gs.Size > 0 || gs.Files > 0))
            {
                string? mHash = gs.ManifestHash;
                if (mHash == null)
                {
                    if (gs.IsDirectory)
                    {
                        if (!FastFs.CaptureDirManifest(gs.Path, includeFileContentHash: true,
                            out mHash, out _, out _, out _, out bool gsUnsafe, MaxManifestContentHashBytes) || gsUnsafe)
                            mHash = null; // Leave null so ApplyVerified pre-check rejects the whole plan on nested links/hardlinks
                    }
                    else if (gs.Size <= MaxManifestContentHashBytes)
                    {
                        mHash = FastFs.ComputeFileSha256(gs.Path);
                    }
                }
                result.Actions.Add(new CleanupAction
                {
                    Category = CleanupCategory.OptInGlobalScratch,
                    Kind = gs.IsDirectory ? ActionKind.Directory : ActionKind.File,
                    TargetPath = gs.Path,
                    SizeBytes = gs.Size,
                    FileCount = gs.Files,
                    Reason = $"顶层默认 scratch ({gs.Name})",
                    RequiresOffline = true,
                    DirManifestHash = gs.IsDirectory ? mHash : null,
                    FileContentSha256 = gs.IsDirectory ? null : mHash,
                    LastWriteFileTime = gs.IsDirectory ? 0 : gs.LastWriteFileTime
                });
            }
        }

        return result;
    }

    private string BackupSummariesDb(bool rotate)
    {
        SafeDeleter.CheckAncestors(SummariesDbPath);
        if (!File.Exists(SummariesDbPath)) throw new IOException("汇总库已消失，请重新扫描。");
        string bdir = Path.Combine(SelfDir, "backups");
        SafeDeleter.CheckAncestors(bdir);
        Directory.CreateDirectory(bdir);
        string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss_fffffff");
        string dst = Path.Combine(bdir, $"{BackupPrefix}{ts}.db");

        var srcCsb = new SqliteConnectionStringBuilder { DataSource = SummariesDbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        var dstCsb = new SqliteConnectionStringBuilder { DataSource = dst, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };

        using (var src = new SqliteConnection(srcCsb.ToString()))
        using (var dstConn = new SqliteConnection(dstCsb.ToString()))
        {
            src.Open();
            dstConn.Open();
            src.BackupDatabase(dstConn);
            using var check = dstConn.CreateCommand();
            check.CommandText = "PRAGMA quick_check";
            if (check.ExecuteScalar() as string != "ok") throw new IOException("备份完整性检查失败");
        }

        if (!rotate) return dst;
        // Keep only latest 3 backups
        bool ManagedBackup(FileInfo file) =>
            (file.Attributes & FileAttributes.ReparsePoint) == 0
            && Regex.IsMatch(file.Name, "^" + BackupPrefix + @"[0-9]{8}_[0-9]{6}(_[0-9]{7})?\.db(\.hub\.pb)?$",
                PlatformPaths.RegexCase | RegexOptions.CultureInvariant);
        var old = new DirectoryInfo(bdir).EnumerateFiles(BackupPrefix + "*.db")
            .Where(ManagedBackup)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Skip(3);
        foreach (var f in old)
        {
            try
            {
                f.Delete();
                string companion = f.FullName + ".hub.pb";
                SafeDeleter.CheckAncestors(companion);
                File.Delete(companion);
            }
            catch { }
        }
        // Also prune any orphaned .hub.pb backups whose paired .db snapshot no longer exists
        foreach (var hubBak in new DirectoryInfo(bdir).EnumerateFiles(BackupPrefix + "*.db.hub.pb"))
        {
            try
            {
                if (!ManagedBackup(hubBak)) continue;
                string pairedDb = hubBak.FullName[..^7];
                if (!SafeDeleter.TryAttributes(pairedDb, out _))
                {
                    SafeDeleter.CheckAncestors(hubBak.FullName);
                    hubBak.Delete();
                }
            }
            catch { }
        }
        return dst;
    }

    // Explicitly disjoint file classes only. Do not treat an empty ConvId
    // as sufficient: e.g. a presence lock is still associated with a session.
    private bool IsIndexIndependentFile(CleanupAction act) =>
        act.ConvId == null && act.Kind is (ActionKind.File or ActionKind.Directory) && act.Category switch
        {
            CleanupCategory.SafeBrowserCaches or CleanupCategory.UpdaterInstallers
                or CleanupCategory.LegacyGeminiAppData or CleanupCategory.OptInGlobalScratch => true,
            CleanupCategory.OrphansAndLocks => string.Equals(Path.GetDirectoryName(act.TargetPath), CrashesDir,
                    PlatformPaths.PathComparison)
                || IsCli && string.Equals(Path.GetDirectoryName(act.TargetPath), CliLogDir, PlatformPaths.PathComparison)
                || string.Equals(Path.GetDirectoryName(act.TargetPath), DaemonDir, PlatformPaths.PathComparison)
                || string.Equals(Path.GetDirectoryName(act.TargetPath), AgyDir, PlatformPaths.PathComparison)
                    && TmpProjectsRegex.IsMatch(Path.GetFileName(act.TargetPath) ?? ""),
            _ => false
        };

    private ApplyResult ApplyVerified(
        ScanResult scan,
        CleanupOptions opts,
        bool unlockedOnly = false,
        Action<string>? onLog = null,
        Action<int, int, string>? onProgress = null)
    {
        var res = new ApplyResult();
        object logLock = new();

        void Emit(string msg)
        {
            lock (logLock)
            {
                res.Lines.Add(msg);
                onLog?.Invoke(msg);
            }
        }

        // Compare only file metadata between groups. Our own deletes advance the directory timestamp.
        static (long Size, long Write)? Stamp(string path)
        {
            if (!FastFs.TryGetPathInfoStrict(path, out var info)) return null;
            if (info.IsReparsePoint) throw new IOException("路径包含链接");
            return (info.Size, info.LastWriteFileTime);
        }
        bool hasSessions = !unlockedOnly && scan.Evidence.Count > 0;
        var summary = hasSessions ? Stamp(SummariesDbPath) : null;
        var wal = hasSessions ? Stamp(SummariesDbPath + "-wal") : null;
        var hub = hasSessions ? Stamp(HubPath) : null;
        var directory = hasSessions ? Stamp(ConvDir) : null;
        bool Unchanged()
        {
            if (!hasSessions) return true;
            try
            {
                return summary == Stamp(SummariesDbPath) && wal == Stamp(SummariesDbPath + "-wal")
                    && hub == Stamp(HubPath) && directory == Stamp(ConvDir);
            }
            catch (Exception ex) when (IsVerificationFailure(ex)) { return false; }
        }

        // Re-check live processes right before deleting!
        var liveProcs = LiveClients();
        bool isRunning = liveProcs.Count > 0;
        if (isRunning && !unlockedOnly)
        {
            Emit($"[已中止] 检测到反重力仍在运行（{liveProcs.Count} 个进程），请先完全退出客户端后再执行全量清理。");
            res.ExitCode = 2;
            return res;
        }

        string logDir = Path.Combine(SelfDir, "logs");
        try { Directory.CreateDirectory(logDir); } catch { }
        string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss_fffffff");
        string logFile = Path.Combine(logDir, unlockedOnly ? $"cleanup_partial_{ts}.log" : $"cleanup_{ts}.log");
        res.LogPath = logFile;
        string modeLabel = unlockedOnly ? "Unlocked-Partial" : "Full-Offline";
        string delLabel = opts.UseRecycleBin ? "RecycleBin" : "Permanent";
        Emit($"# Antigravity Cleaner Log ({modeLabel} / {delLabel}) {ts}");

        if (scan.DbLoadFailed)
        {
            Emit($"[安全锁定] 汇总库读取失败（{scan.DbLoadError}），已保留会话、工作区及 SQLite 索引。");
        }

        // Build executable file/directory worklist upfront so progress bar is determinate & smooth
        var fileActions = new List<CleanupAction>();
        foreach (var act in scan.Actions)
        {
            if (act.Kind == ActionKind.DbRows || act.Category == CleanupCategory.SqliteVacuum) continue;
            if ((isRunning || unlockedOnly) && act.RequiresOffline)
            {
                res.SkippedCount++;
                continue;
            }
            if (string.IsNullOrEmpty(act.TargetPath)) continue;
            fileActions.Add(act);
        }

        bool shouldRunSqlite = !isRunning && !unlockedOnly && opts.IncludeVacuum && !scan.DbLoadFailed
                               && (scan.Actions.Any(a => a.Category == CleanupCategory.SqliteVacuum)
                                   || scan.TargetConvIdsForDb.Count > 0
                                   || scan.StaleDbRows.Count > 0);

        // Refuse the whole plan before separating a conversation database from a blocked workspace.
        try
        {
            foreach (var act in fileActions)
            {
                var path = act.TargetPath!;
                Deleter.ValidateTarget(path);
                if (!SafeDeleter.TryAttributes(path, out var attrs)
                    || ((attrs & FileAttributes.Directory) != 0) != (act.Kind == ActionKind.Directory))
                    throw new IOException($"目标已消失或类型变化 {path}");
                if (opts.UseRecycleBin)
                    SafeDeleter.ValidateRecycleTarget(path, attrs, SafeDeleter.ContainsReparsePoint);
                else if (FastFs.ContainsUnsafeTree(path))
                    throw new IOException($"目录含有链接，已保留 {path}");
            }
            if (shouldRunSqlite)
                PrecheckIndexWritableSchema();
        }
        catch (Exception ex)
        {
            Emit($"[中止] 预检未通过，未删除任何项目。{ex.Message}");
            res.ExitCode = 2;
            try { File.WriteAllLines(logFile, res.Lines, Encoding.UTF8); } catch { }
            return res;
        }

        int safeTotal = Math.Max(1, fileActions.Count + (shouldRunSqlite ? 2 : 0));
        int doneSteps = 0;
        onProgress?.Invoke(0, safeTotal, "准备执行安全清理…");

        // The recovery record describes the index copies only. It never
        // implies the conversation files can be restored.
        string? backupHash = null;
        bool includeHub = scan.Hub.Exists && scan.TargetConvIdsForDb.Count > 0;
        if (shouldRunSqlite)
        {
            res.IndexBackup = Recovery.RecoveryRecord.Prepare(includeHub ? 2 : 1);
            onProgress?.Invoke(doneSteps, safeTotal, "正在备份 conversation_summaries.db…");
            try
            {
                string bak = BackupSummariesDb(opts.OnlyIds.Count == 0);
                res.BackupPath = bak;
                backupHash = BackupDigest(bak) ?? throw new IOException("无法核对汇总库备份");
                res.IndexBackup = res.IndexBackup.RecordBackupVerification(1);
                if (includeHub)
                {
                    SafeDeleter.CheckAncestors(HubPath);
                    File.Copy(HubPath, bak + ".hub.pb", false);
                    if (HubIndex.Read(bak + ".hub.pb").Digest != scan.Hub.Digest)
                        throw new IOException("辅助索引备份内容已变化");
                    res.IndexBackup = res.IndexBackup.RecordBackupVerification(2);
                }
                Emit($"[备份] 已自动备份汇总库至：{bak}");
            }
            catch (Exception ex)
            {
                if (!res.IndexBackup.BackupVerificationAttempted)
                    res.IndexBackup = res.IndexBackup.RecordBackupVerification(null);
                Emit($"[中止] 备份 conversation_summaries.db 失败，停止删除：{ex.Message}");
                res.ExitCode = 3;
                try { File.WriteAllLines(logFile, res.Lines, Encoding.UTF8); } catch { }
                return res;
            }
            doneSteps++;
            onProgress?.Invoke(doneSteps, safeTotal, "汇总库备份完成");
        }

        // Only the new, private backup copies are held. No live database
        // connection or user file is held open by this backup guard.
        using var backupHandles = new IndexBackupHandles();
        bool recheckOk;
        string? recheckError = null;
        try
        {
            if (shouldRunSqlite && res.BackupPath is { } backup)
            {
                res.IndexBackup = res.IndexBackup.RecordBackupVerification(null);
                backupHandles.Protect(backup);
                if (includeHub) backupHandles.Protect(backup + ".hub.pb");
                var backupCheck = CheckBackupCopies(backup, backupHash!, includeHub ? scan.Hub.Digest : null);
                res.IndexBackup = backupCheck;
                if (backupCheck.Status != Recovery.RecoveryStatus.Available)
                    throw new IOException("索引备份已变化或无法核实，请重新扫描。");
            }
            recheckOk = (unlockedOnly || !ClientStarted()) && Unchanged()
                && scan.WhitelistedPrefixes.SetEquals(GetKeepPrefixes())
                && fileActions.Where(a => a.ConvId != null).GroupBy(a => a.ConvId)
                    .All(group => MembersUnchanged(group.ToList(), scan));
        }
        catch (Exception ex) when (IsVerificationFailure(ex))
        {
            recheckOk = false;
            recheckError = ex.Message;
        }
        if (!recheckOk)
        {
            Emit(recheckError ?? "[中止] 备份期间清单、进程或白名单已变化，请重新扫描。");
            res.ExitCode = 2;
            try { File.WriteAllLines(logFile, res.Lines, Encoding.UTF8); } catch { }
            return res;
        }

        try { RequireIdleFiles(fileActions); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Emit($"[中止] 会话成员被占用或无法读取，本轮未删除。{ex.Message}");
            res.ExitCode = 2;
            try { File.WriteAllLines(logFile, res.Lines, Encoding.UTF8); } catch { }
            return res;
        }

        // Record intent durably before the first destructive operation.
        PendingMarker? ownMarker = fileActions.Count > 0 || shouldRunSqlite
            ? MarkStart(fileActions, scan, res.BackupPath, shouldRunSqlite, backupHash, includeHub ? scan.Hub.Digest : null) : null;
        bool indexWasPlanned = shouldRunSqlite;
        bool indexIndependentBatch = !indexWasPlanned && scan.TargetConvIdsForDb.Count == 0
            && scan.StaleDbRows.Count == 0 && fileActions.Count > 0 && fileActions.All(IsIndexIndependentFile);
        var completedFileActions = new HashSet<CleanupAction>();

        // 2. Delete files & directories (shared per-conversation grouped verification for both Recycle Bin & Permanent)
        int okCount = 0;
        int failCount = 0;
        int missingCount = 0;
        long freedBytes = 0;

        var children = scan.TargetParents.ToLookup(p => p.Value, p => p.Key, StringComparer.OrdinalIgnoreCase);
        List<List<CleanupAction>> BuildExecutionBatches(List<CleanupAction> actions, bool useRecycleBin)
        {
            var batches = new List<List<CleanupAction>>();
            int idx = 0;
            while (idx < actions.Count)
            {
                int count = 1;
                string? batchCid = actions[idx].ConvId;
                if (batchCid != null)
                {
                    while (idx + count < actions.Count
                        && string.Equals(actions[idx + count].ConvId, batchCid, StringComparison.OrdinalIgnoreCase))
                        count++;
                }
                else if (useRecycleBin)
                {
                    int maxBatch = actions[idx].Category is CleanupCategory.LegacyGeminiAppData
                        or CleanupCategory.OptInActiveScratch or CleanupCategory.OptInGlobalScratch
                        or CleanupCategory.UpdaterInstallers ? 1 : 100;
                    while (count < maxBatch && idx + count < actions.Count
                        && actions[idx + count].ConvId == null
                        && actions[idx + count].Category == actions[idx].Category)
                        count++;
                }
                batches.Add(actions.GetRange(idx, count));
                idx += count;
            }
            // Stable postorder. An approved child is still a live dependency until
            // its group has actually succeeded. Do not sort unrelated trees by depth.
            var byId = batches.Where(g => g[0].ConvId != null)
                .ToDictionary(g => g[0].ConvId!, StringComparer.OrdinalIgnoreCase);
            var ordered = new List<List<CleanupAction>>(batches.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<(string Id, bool Emit)>();
            foreach (var group in batches)
            {
                if (group[0].ConvId is not { } id) { ordered.Add(group); continue; }
                stack.Push((id, false));
                while (stack.TryPop(out var node))
                {
                    if (node.Emit) { ordered.Add(byId[node.Id]); continue; }
                    if (!seen.Add(node.Id)) continue;
                    stack.Push((node.Id, true));
                    foreach (var child in children[node.Id].Reverse()) stack.Push((child, false));
                }
            }
            return ordered;
        }

        var completedConvIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool GroupReady(List<CleanupAction> batch, int firstRemaining = 0)
        {
            if (batch[0].ConvId is { } id && children[id].Any(child =>
                !completedConvIds.Contains(child) || !NoConversationFiles(child))) return false;
            return MembersUnchanged(batch, scan, firstRemaining) && Unchanged();
        }

        if (opts.UseRecycleBin)
        {
            var batches = BuildExecutionBatches(fileActions, useRecycleBin: true);
            int processed = 0;
            foreach (var batch in batches)
            {
                int i = processed;
                int count = batch.Count;
                processed += count;
                string? batchCid = batch[0].ConvId;
                var paths = new string[count];
                for (int j = 0; j < count; j++)
                    paths[j] = batch[j].TargetPath!;

                onProgress?.Invoke(doneSteps, safeTotal, $"正在批量移入回收站 ({i + 1}–{i + count}/{fileActions.Count})…");
                if (!unlockedOnly && ClientStarted())
                {
                    res.SkippedCount += fileActions.Count - i;
                    failCount++;
                    Emit("[中止] 客户端已启动，未提交下一批回收。");
                    break;
                }
                if (!GroupReady(batch))
                {
                    res.SkippedCount += fileActions.Count - i;
                    failCount++;
                    Emit("[中止] 会话整组、外部引用、工作区、保护链、内容或白名单刚刚发生变化，已停止回收。");
                    break;
                }
                if (batchCid != null) OnBeforeFileAction(true);
                Func<string, bool>? matchesApproved = null;
                if (batch.Any(a => a.ApprovedResidual.HasValue))
                {
                    var approvals = batch.ToDictionary(a => Path.GetFullPath(a.TargetPath!),
                        a => a.ApprovedResidual, PlatformPaths.PathComparer);
                    matchesApproved = path => approvals.TryGetValue(path, out var approved) && (approved == null
                        || (FastFs.TryCaptureResidualWitness(path, out var current) && current == approved.Value));
                }
                var batchRes = Deleter.DeletePathsRecycleBinBatch(paths, requireWholeBatch: batchCid != null,
                    matchesApproved: matchesApproved);
                if (batchCid != null) directory = Stamp(ConvDir);
                bool partialBatchFailed = false;

                for (int j = 0; j < count; j++)
                {
                    var act = batch[j];
                    var (ok, msg) = batchRes[j];
                    if (ok && msg == "already_missing")
                    {
                        partialBatchFailed = true;
                        res.SkippedCount++;
                        Emit($"[跳过] 目标已不存在 {act.TargetPath}");
                    }
                    else if (ok && msg == "recycled_partial")
                    {
                        okCount++;
                        freedBytes += act.SizeBytes;
                        partialBatchFailed = true;
                        Emit($"[OK:部分移入回收站] {Formatters.FormatSize(act.SizeBytes),10} | {act.Reason} | {act.TargetPath}");
                    }
                    else if (ok)
                    {
                        if (msg == "recycled") completedFileActions.Add(act);
                        okCount++;
                        freedBytes += act.SizeBytes;
                        Emit($"[OK:{msg}] {Formatters.FormatSize(act.SizeBytes),10} | {act.Reason} | {act.TargetPath}");
                    }
                    else
                    {
                        failCount++;
                        Emit($"[FAIL] {act.TargetPath} -> {msg}");
                    }
                }

                doneSteps += count;
                string lastLabel = $"{batch[count - 1].Reason} ({Formatters.FormatSize(batch[count - 1].SizeBytes)})";
                onProgress?.Invoke(doneSteps, safeTotal, lastLabel);
                if (failCount > 0 || partialBatchFailed || (!unlockedOnly && ClientStarted()))
                {
                    int remaining = fileActions.Count - i - count;
                    res.SkippedCount += remaining;
                    if (remaining > 0) Emit($"[停止回收] 未继续处理剩余 {remaining} 项。");
                    if (failCount == 0 && (partialBatchFailed || remaining > 0)) failCount++;
                    break;
                }
                if (batchCid != null)
                    completedConvIds.Add(batchCid);
            }
        }
        else if (fileActions.Count > 0)
        {
            // Keep conversation and deliverable/directory operations ordered and guarded.
            bool needsMemberCheck = fileActions.Any(x => x.ConvId != null || x.RequiresOffline || x.Kind == ActionKind.Directory
                || x.Category is CleanupCategory.OptInActiveScratch or CleanupCategory.OptInGlobalScratch
                    or CleanupCategory.UpdaterInstallers or CleanupCategory.LegacyGeminiAppData);
            long lastProgressTick = 0;
            long minProgressIntervalTicks = Stopwatch.Frequency / 60; // ~16ms UI throttle

            if (!needsMemberCheck)
            {
                int dop = Math.Clamp(Environment.ProcessorCount, 2, 8);
                Parallel.ForEach(
                    fileActions,
                    new ParallelOptions { MaxDegreeOfParallelism = dop },
                    act =>
                    {
                        var (ok, msg) = act.ApprovedResidual is { } approved
                            ? Deleter.DeleteApprovedResidual(act.TargetPath!, approved)
                            : Deleter.DeletePath(act.TargetPath!, useRecycleBin: false);
                        if (ok && msg == "already_missing")
                        {
                            Interlocked.Increment(ref missingCount);
                            Emit($"[跳过] 目标已不存在 {act.TargetPath}");
                        }
                        else if (ok)
                        {
                            Interlocked.Increment(ref okCount);
                            Interlocked.Add(ref freedBytes, act.SizeBytes);
                            if (msg == "deleted")
                                lock (completedFileActions) completedFileActions.Add(act);
                            Emit($"[OK:{msg}] {Formatters.FormatSize(act.SizeBytes),10} | {act.Reason} | {act.TargetPath}");
                        }
                        else
                        {
                            Interlocked.Increment(ref failCount);
                            Emit($"[FAIL] {act.TargetPath} -> {msg}");
                        }

                        int step = Interlocked.Increment(ref doneSteps);
                        if (onProgress != null)
                        {
                            long nowTick = Stopwatch.GetTimestamp();
                            long prevTick = Interlocked.Read(ref lastProgressTick);
                            if (fileActions.Count <= 32
                                || step == fileActions.Count
                                || (nowTick - prevTick >= minProgressIntervalTicks
                                    && Interlocked.CompareExchange(ref lastProgressTick, nowTick, prevTick) == prevTick))
                            {
                                onProgress.Invoke(step, safeTotal, $"{act.Reason} ({Formatters.FormatSize(act.SizeBytes)})");
                            }
                        }
                    });
            }
            else
            {
                var batches = BuildExecutionBatches(fileActions, useRecycleBin: false);
                int processed = 0;
                bool aborted = false;
                foreach (var batch in batches)
                {
                    if (aborted) break;
                    string? batchCid = batch[0].ConvId;
                    bool stopForClient = !unlockedOnly && (batchCid != null || batch[0].RequiresOffline) && ClientStarted();
                    if (stopForClient || failCount != 0)
                    {
                        aborted = true;
                        if (failCount == 0) failCount++;
                        res.SkippedCount += fileActions.Count - processed;
                        Emit("[中止] 客户端已启动或前项失败，停止后续删除。");
                        break;
                    }
                    if (!GroupReady(batch))
                    {
                        aborted = true;
                        if (failCount == 0) failCount++;
                        res.SkippedCount += fileActions.Count - processed;
                        Emit("[中止] 会话整组、外部引用、工作区、保护链、内容或白名单刚刚发生变化，停止后续删除。");
                        break;
                    }

                    bool batchFailed = false;
                    for (int j = 0; j < batch.Count; j++)
                    {
                        var act = batch[j];
                        if (j > 0)
                        {
                            bool midClient = !unlockedOnly && (act.ConvId != null || act.RequiresOffline) && ClientStarted();
                            if (midClient || !GroupReady(batch, j))
                            {
                                aborted = true;
                                batchFailed = true;
                                if (failCount == 0) failCount++;
                                res.SkippedCount += fileActions.Count - processed;
                                Emit("[中止] 同组动作之间目标状态发生变化，停止后续删除。");
                                break;
                            }
                        }

                        bool isConvDb = act.Kind == ActionKind.File && act.ConvId != null
                            && act.TargetPath!.Equals(Path.Combine(ConvDir, act.ConvId + ".db"), PlatformPaths.PathComparison);
                        if (batchCid != null) OnBeforeFileAction(false);
                        var (ok, msg) = isConvDb
                            ? Deleter.DeleteVerifiedFile(act.TargetPath!, act.SizeBytes, act.LastWriteFileTime)
                            : act.ApprovedResidual is { } approved
                                ? Deleter.DeleteApprovedResidual(act.TargetPath!, approved)
                                : Deleter.DeletePath(act.TargetPath!, useRecycleBin: false);
                        if (batchCid != null && PlatformPaths.PathComparer.Equals(Path.GetDirectoryName(act.TargetPath), ConvDir))
                            directory = Stamp(ConvDir);
                        processed++;
                        if (ok && msg == "already_missing")
                        {
                            missingCount++;
                            if (batchCid != null) { batchFailed = true; failCount++; }
                            Emit($"[跳过] 目标已不存在 {act.TargetPath}");
                        }
                        else if (ok)
                        {
                            if (msg == "deleted") completedFileActions.Add(act);
                            okCount++;
                            freedBytes += act.SizeBytes;
                            Emit($"[OK:{msg}] {Formatters.FormatSize(act.SizeBytes),10} | {act.Reason} | {act.TargetPath}");
                        }
                        else
                        {
                            failCount++;
                            batchFailed = true;
                            Emit($"[FAIL] {act.TargetPath} -> {msg}");
                        }

                        int step = ++doneSteps;
                        if (onProgress != null)
                        {
                            long nowTick = Stopwatch.GetTimestamp();
                            if (fileActions.Count <= 32
                                || step == fileActions.Count
                                || nowTick - lastProgressTick >= minProgressIntervalTicks)
                            {
                                lastProgressTick = nowTick;
                                onProgress.Invoke(step, safeTotal, $"{act.Reason} ({Formatters.FormatSize(act.SizeBytes)})");
                            }
                        }

                        if (batchFailed)
                        {
                            aborted = true;
                            int remaining = fileActions.Count - processed;
                            if (remaining > 0) res.SkippedCount += remaining;
                            break;
                        }
                    }

                    if (!batchFailed && !aborted && batchCid != null)
                        completedConvIds.Add(batchCid);
                }
            }
        }

        res.OkCount = okCount;
        res.FailCount = failCount;
        res.SkippedCount += missingCount;
        if (opts.UseRecycleBin) res.RecycledBytes = freedBytes;
        else res.FreedBytes = freedBytes;

        // Never prune parent/FTS rows when the batch was partial or changed underneath us.
        if (shouldRunSqlite && (failCount != 0 || res.SkippedCount != 0 || ClientStarted()))
        {
            shouldRunSqlite = false;
            res.SkippedCount++;
            if (res.FailCount == 0) res.FailCount++;
            Emit("[保留索引] 文件未全部处理或反重力已启动，已跳过全部索引变更与压缩。");
        }

        // 3. Clean SQLite rows + WAL checkpoint + VACUUM (offline only, strictly after all deletions)
        bool sqliteCommitted = false;
        bool indexMaintenanceCompleted = false;
        if (shouldRunSqlite)
        {
            onProgress?.Invoke(doneSteps, safeTotal, "正在清理 SQLite 索引并 VACUUM 压缩…");
            var allDelIds = scan.TargetConvIdsForDb
                .Union(scan.StaleDbRows, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            try
            {
                SafeDeleter.CheckAncestors(SummariesDbPath);
                if (ClientStarted() || !Unchanged())
                    throw new IOException("客户端已启动或辅助索引变化。");
                long beforeSz = new FileInfo(SummariesDbPath).Length;
                foreach (string cid in allDelIds)
                {
                    if (!ParseCache.IsUuid(cid.AsSpan()) ||
                        !NoConversationFiles(cid))
                        throw new IOException("会话文件仍存在或标识不合法，已保留索引。");
                }
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = SummariesDbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 15
                };
                using (var conn = new SqliteConnection(csb.ToString()))
                {
                    conn.Open();
                    if (allDelIds.Count > 0)
                    {
                        using var tx = conn.BeginTransaction();
                        ValidateIndexBeforeDelete(conn, tx, scan);
                        CheckIndexForeignKeys(conn, tx);
                        bool parents = HasTable(conn, tx, "conversation_parents");
                        bool fts = HasTable(conn, tx, "conversations_fts");
                        foreach (var ids in allDelIds.Chunk(400))
                        {
                            DeleteBatch(conn, tx, "conversation_summaries", ids);
                            if (parents) DeleteBatch(conn, tx, "conversation_parents", ids);
                            if (fts) DeleteBatch(conn, tx, "conversations_fts", ids);
                        }
                        using var stagedHub = PrepareHubCommit(scan, res.BackupPath! + ".hub.pb");
                        OnBeforeIndexCommit();
                        // Check the remaining reference sources once, without opening any conversation databases.
                        foreach (var file in scan.ConversationFiles)
                            if (!scan.TargetConvIdsForDb.Contains(file.Name[..file.Name.IndexOf('.')])
                                && Stamp(file.FullPath) != (file.Size, file.LastWriteFileTime))
                                throw new IOException("会话库已变化，回滚索引事务。");
                        if (ClientStarted() || directory != Stamp(ConvDir)
                            || !scan.WhitelistedPrefixes.SetEquals(GetKeepPrefixes()))
                            throw new IOException("客户端已启动、会话目录或白名单变化，回滚索引事务。");
                        tx.Commit();
                        sqliteCommitted = true;
                        OnSummaryCommitted();
                        FinalizeHubCommit(stagedHub, scan.Hub);
                    }

                    if (ClientStarted()) throw new IOException("客户端已启动，跳过压缩。");
                    using (var walCmd = conn.CreateCommand())
                    {
                        walCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        walCmd.ExecuteNonQuery();
                    }
                    using (var vacCmd = conn.CreateCommand())
                    {
                        vacCmd.CommandText = "VACUUM;";
                        vacCmd.ExecuteNonQuery();
                    }
                }

                long afterSz = new FileInfo(SummariesDbPath).Length;
                long saved = Math.Max(0, beforeSz - afterSz);
                res.FreedBytes += saved;
                res.OkCount++;
                indexMaintenanceCompleted = true;
                Emit($"[SQLite] 移除 {allDelIds.Count} 条索引记录并完成 VACUUM：{Formatters.FormatSize(beforeSz)} -> {Formatters.FormatSize(afterSz)}（回收 {Formatters.FormatSize(saved)}）");
            }
            catch (Exception ex)
            {
                res.FailCount++;
                if (sqliteCommitted)
                    Emit($"[部分完成] SQLite 主汇总索引已提交，但辅助索引同步或压缩未完成：{ex.Message}（原始库与辅助索引已在 backups/ 备份，已保留中断锁定记录）");
                else
                {
                    Emit($"[SQLite 失败] {ex.Message}（原始库已在 backups/ 备份）");
                    if (okCount > 0)
                        Emit($"[部分完成] 已处理 {okCount} 个文件或目录。索引事务回滚无法恢复这些文件，请核对中断记录。");
                }
            }

            doneSteps++;
        }

        // Invalidate cached snapshot after destructive modifications
        _lastSnapshot = null;

        onProgress?.Invoke(0, 0, "正在复扫并核对原路径和索引…");
        var check = VerifyCleanup(scan, opts, unlockedOnly, Emit, indexIndependentBatch: indexIndependentBatch);
        // Retry transient read failures once. Never retry any destructive step,
        // reset the intent record, or treat a remaining target as transient.
        if (ownMarker != null && res.FailCount == 0 && check.RemainingPaths == 0 &&
            check.RemainingIds is not > 0 && (check.UnknownPaths > 0 || check.RetryTargetChecks))
        {
            Emit("[复扫·只读重试] 再核对一次本轮结果，不会再次删除。");
            Thread.Sleep(100);
            check = VerifyCleanup(scan, opts, unlockedOnly, Emit, indexIndependentBatch: indexIndependentBatch);
        }
        res.Verification = check;
        bool clientChanged = !unlockedOnly && (indexWasPlanned || fileActions.Any(a => a.RequiresOffline))
            && ClientStarted();
        if (clientChanged)
        {
            check.UnrelatedChecksLimited = false;
            check.Error = "完成核验前客户端已启动或处于占用，已保留恢复信息。";
        }
        bool allTargetWorkVerified = check.TargetsVerified && res.FailCount == 0
            && completedFileActions.Count == fileActions.Count && (!indexWasPlanned || indexMaintenanceCompleted);
        bool markerIntact = true;
        if (ownMarker is { } marker)
        {
            try
            {
                SafeDeleter.CheckAncestors(MarkerPath);
                if (allTargetWorkVerified)
                {
                    // Only remove this invocation's complete, byte-matched record.
                    // An externally changed or historical marker is never auto-archived.
                    var removed = FastFs.DeleteFileHandleBound(MarkerPath, marker.Digest);
                    if (!removed.Ok || removed.Message != "deleted" || SafeDeleter.TryAttributes(MarkerPath, out _))
                        throw new IOException("中断记录有变化或无法移除");
                    if (check.UnrelatedChecksLimited)
                        Emit("[本轮完成] 本轮目标已核实；范围外索引仍受限，保留巡检重试。");
                }
                else
                {
                    if (!StringComparer.OrdinalIgnoreCase.Equals(BackupDigest(MarkerPath), marker.Digest))
                        throw new IOException("中断记录有变化或无法核实");
                    Emit("[安全锁定] 文件和索引未同步或结果未完整核实，已保留中断记录。");
                }
            }
            catch (Exception ex) when (IsVerificationFailure(ex))
            {
                markerIntact = false;
                // A missing marker outside the successful handle-bound removal
                // must not leave the next run unlocked. Reinstate only our own
                // bytes with a non-overwriting create; never touch a replacement.
                try
                {
                    SafeDeleter.CheckAncestors(MarkerPath);
                    if (!SafeDeleter.TryAttributes(MarkerPath, out _))
                    {
                        SavePrivateBytes(MarkerPath, marker.Bytes, replace: false);
                        Emit("[安全锁定] 本轮记录被移除，已恢复原恢复标记，未再次删除任何目标。");
                    }
                }
                catch (Exception restoreFailure) when (IsVerificationFailure(restoreFailure))
                {
                    Emit("[安全锁定] 无法确认恢复标记仍可用，请不要直接重试。");
                }
                res.FailCount++;
                check.UnrelatedChecksLimited = false;
                check.Error = "中断记录有变化或无法移除，请先核对。";
                Emit("[安全锁定] " + check.Error);
            }
        }
        if (allTargetWorkVerified && markerIntact)
            res.Completion = res.SkippedCount > 0 || check.DeferredItems > 0 ? CleanupCompletion.Partial
                : check.UnrelatedChecksLimited ? CleanupCompletion.CompleteWithUnrelatedLimitations
                : CleanupCompletion.Complete;
        else if (markerIntact && res.OkCount > 0 && (res.FailCount > 0 || res.SkippedCount > 0))
            res.Completion = CleanupCompletion.Partial;

        if (markerIntact && check.PendingItems.HasValue)
        {
            bool verifiedIndex = indexMaintenanceCompleted && check.TargetsVerified && !clientChanged;
            foreach (var action in completedFileActions)
            {
                if (!check.VerifiedAbsentPaths.Contains(action.TargetPath!)) continue;
                if (action.ConvId is { } cid)
                {
                    if (!completedConvIds.Contains(cid) || (scan.TargetConvIdsForDb.Contains(cid) ? !verifiedIndex : !allTargetWorkVerified))
                        continue;
                }
                else if ((!check.TargetsVerified || check.UnrelatedChecksLimited || !allTargetWorkVerified)
                    && !IsIndexIndependentFile(action))
                    continue;
                if (clientChanged && action.RequiresOffline) continue;
                res.VerifiedVisualActions.Add(CleanupActionKey.From(action));
            }
        }
        Emit($"[复扫] {check.Summary}");
        onProgress?.Invoke(safeTotal, safeTotal, "复扫结束");
        string outcome = res.Completion is CleanupCompletion.Complete or CleanupCompletion.CompleteWithUnrelatedLimitations
            ? "完成" : "需检查";
        Emit($"[{outcome}] 成功 {res.OkCount} 项，跳过 {res.SkippedCount} 项，失败 {res.FailCount} 项 | 移入回收站 {Formatters.FormatSize(res.RecycledBytes)} · 预计释放 {Formatters.FormatSize(res.FreedBytes)}");
        try { File.WriteAllLines(logFile, res.Lines, Encoding.UTF8); } catch { }

        // Only a desktop-only installation can finish the entire cycle with one manual clean.
        if (!opts.AutoMode && !IsCli && !Directory.Exists(PeerDataDir)
            && opts.OnlyIds.Count == 0 && !isRunning && !unlockedOnly
            && !scan.DbLoadFailed && !scan.HasUnverifiedIndexedRefs
            && res.FailCount == 0 && res.SkippedCount == 0
            && res.Completion == CleanupCompletion.Complete && res.Verification.Passed)
        {
            SchedulerHelper.RecordFullClean(SelfDir, res.FreedBytes);
        }

        res.ExitCode = res.FailCount == 0 && res.Verification.Passed
            && (ownMarker == null || (allTargetWorkVerified && markerIntact)) ? 0 : 1;
        return res;
    }

    private static void DeleteBatch(SqliteConnection conn, SqliteTransaction tx, string table, string[] ids)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var names = Enumerable.Range(0, ids.Length).Select(i => $"@p{i}").ToArray();
        for (int i = 0; i < ids.Length; i++)
            cmd.Parameters.AddWithValue(names[i], ids[i]);
        string filter = $"FROM {table} WHERE conversation_id IN ({string.Join(",", names)})";
        cmd.CommandText = "SELECT count(*) " + filter;
        long expected = (long)cmd.ExecuteScalar()!;
        cmd.CommandText = "DELETE " + filter;
        if ((table == "conversation_summaries" && expected != ids.Length) || cmd.ExecuteNonQuery() != expected)
            throw new IOException("索引删除行数不符，回滚索引事务。");
    }

    private static Version? ParseVersionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string core = raw.Trim().Split(['-', '+', ' '], 2)[0];
        if (!Version.TryParse(core, out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
    }

    private Version? ReadExeVersion(string path)
    {
        if (TestVersionReader != null)
        {
            var v = TestVersionReader(path);
            return v == null ? null : new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return ParseVersionString(info.FileVersion) ?? ParseVersionString(info.ProductVersion);
        }
        catch { return null; }
    }

    // Only allow LocalUpdater\pending when every file is >= 24h old, contains only known
    // updater extensions with no subdirectories/links, and every installer version <= installed client.
    private bool IsStalePendingUpdaterDir(FastEntry pendingDir, DateTime nowUtc, out long totalBytes, out int fileCount)
    {
        totalBytes = 0;
        fileCount = 0;
        if (!pendingDir.IsDirectory || pendingDir.IsReparsePoint
            || !pendingDir.Name.Equals("pending", PlatformPaths.PathComparison))
            return false;
        try
        {
            string installedExe = InstalledClientExeOverride
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "antigravity", "Antigravity.exe");
            if (!File.Exists(installedExe)) return false;
            var installedVer = ReadExeVersion(installedExe);
            if (installedVer == null) return false;

            SafeDeleter.CheckAncestors(pendingDir.FullPath);
            var entries = FastFs.ListDirectory(pendingDir.FullPath, includeFiles: true, includeDirs: true, requireComplete: true);
            if (entries.Count == 0) return false;

            bool hasInstaller = false;
            long bytes = 0;
            for (int j = 0; j < entries.Count; j++)
            {
                var item = entries[j];
                if (item.IsDirectory || item.IsReparsePoint) return false;
                if ((nowUtc - item.LastWriteTimeUtc).TotalDays < 1.0) return false;
                string ext = PlatformPaths.FoldCase(Path.GetExtension(item.Name));
                if (ext is not (".exe" or ".msi" or ".tmp" or ".blockmap" or ".nupkg" or ".json")) return false;
                if (ext is ".exe" or ".msi")
                {
                    var pendingVer = ReadExeVersion(item.FullPath);
                    if (pendingVer == null || pendingVer > installedVer) return false;
                    hasInstaller = true;
                }
                bytes += item.Size;
            }
            if (!hasInstaller) return false;
            totalBytes = bytes;
            fileCount = entries.Count;
            return true;
        }
        catch { return false; }
    }

    private static bool HasTable(SqliteConnection conn, SqliteTransaction? tx, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = $name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() != null;
    }
}
