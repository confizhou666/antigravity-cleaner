using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AntigravityCleaner.Perf;

internal readonly struct PbtxtFlags
{
    public readonly bool ArchivedTrue;
    public readonly bool ArchivedFalse;
    public readonly bool PinnedTrue;
    public readonly bool StarredTrue;
    public readonly string Title;

    public PbtxtFlags(bool archivedTrue, bool archivedFalse, bool pinnedTrue, bool starredTrue, string title)
    {
        ArchivedTrue = archivedTrue;
        ArchivedFalse = archivedFalse;
        PinnedTrue = pinnedTrue;
        StarredTrue = starredTrue;
        Title = title;
    }
}

/// <summary>
/// Preview-only annotation, relation and reference cache. Execution bypasses persisted results
/// and does not rely on cache availability or successful persistence.
/// </summary>
internal sealed class ParseCache
{
    private const int CacheVersion = 3;
    private const long MaxCacheBytes = 32L * 1024 * 1024;

    private static readonly Regex ArchivedTrueRegex = new(@"\barchived\s*:\s*true\b", RegexOptions.Compiled);
    private static readonly Regex ArchivedFalseRegex = new(@"\barchived\s*:\s*false\b", RegexOptions.Compiled);
    private static readonly Regex PinnedTrueRegex = new(@"\bpinned\s*:\s*true\b", RegexOptions.Compiled);
    private static readonly Regex StarredTrueRegex = new(@"\bstarred\s*:\s*true\b", RegexOptions.Compiled);
    private static readonly Regex TitleRegex = new(@"\btitle\s*:\s*""((?:[^""\\]|\\.)*)""", RegexOptions.Compiled);

    private readonly string _cachePath;
    private readonly ConcurrentDictionary<string, CachedPbtxt> _pbtxt = new(PlatformPaths.PathComparer);
    private readonly ConcurrentDictionary<string, CachedRelation> _rel = new(PlatformPaths.PathComparer);
    private readonly ConcurrentDictionary<string, CachedRefEntry> _refs = new(PlatformPaths.PathComparer);
    private readonly object _ioLock = new();
    private volatile bool _loaded;
    private volatile bool _dirty;
    private int _generation;

    private sealed class CacheFileModel
    {
        [JsonRequired, JsonPropertyName("v")] public int Version { get; set; } = CacheVersion;
        [JsonRequired, JsonPropertyName("g")] public int Generation { get; set; }
        [JsonRequired, JsonPropertyName("p")] public Dictionary<string, CachedPbtxt> Pbtxt { get; set; } = new(PlatformPaths.PathComparer);
        [JsonRequired, JsonPropertyName("r")] public Dictionary<string, CachedRelation> Rel { get; set; } = new(PlatformPaths.PathComparer);
        [JsonRequired, JsonPropertyName("x")] public Dictionary<string, CachedRefEntry> Refs { get; set; } = new(PlatformPaths.PathComparer);
    }

    private sealed class CachedRelation
    {
        [JsonRequired, JsonPropertyName("l")] public long Len { get; set; }
        [JsonRequired, JsonPropertyName("m")] public long MtimeTicks { get; set; }
        [JsonRequired, JsonPropertyName("sh")] public string SummaryHash { get; set; } = "";
        [JsonRequired, JsonPropertyName("g")] public int Gen { get; set; }
    }

    private sealed class CachedRefEntry
    {
        [JsonRequired, JsonPropertyName("l")] public long Len { get; set; }
        [JsonRequired, JsonPropertyName("m")] public long MtimeTicks { get; set; }
        [JsonRequired, JsonPropertyName("sh")] public string SummaryHash { get; set; } = "";
        [JsonRequired, JsonPropertyName("t")] public string[] Targets { get; set; } = [];
        [JsonRequired, JsonPropertyName("g")] public int Gen { get; set; }
    }

    private sealed class CachedPbtxt
    {
        [JsonRequired, JsonPropertyName("l")] public long Len { get; set; }
        [JsonRequired, JsonPropertyName("m")] public long MtimeTicks { get; set; }
        [JsonRequired, JsonPropertyName("at")] public bool ArchivedTrue { get; set; }
        [JsonRequired, JsonPropertyName("af")] public bool ArchivedFalse { get; set; }
        [JsonRequired, JsonPropertyName("pt")] public bool PinnedTrue { get; set; }
        [JsonRequired, JsonPropertyName("st")] public bool StarredTrue { get; set; }
        [JsonRequired, JsonPropertyName("ti")] public string Title { get; set; } = "";
        [JsonRequired, JsonPropertyName("g")] public int Gen { get; set; }
    }

    public ParseCache(string selfDir, string fileName = "file_parse_cache.json")
    {
        _cachePath = Path.Combine(selfDir, "cache", fileName);
    }

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true
    };

    private static bool IsCacheFailure(Exception ex) => ex is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or InvalidOperationException or JsonException
        or ArgumentException or NotSupportedException;

    public void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_ioLock)
        {
            if (_loaded) return;
            try
            {
                SafeDeleter.CheckAncestors(_cachePath);
                if (!FastFs.TryGetPathInfoStrict(_cachePath, out var info)
                    || info.IsDirectory || info.IsReparsePoint || info.Size <= 0 || info.Size > MaxCacheBytes)
                    return;

                // Read a single version. A concurrent writer may publish a replacement,
                // but must not modify the file being deserialized in place.
                using var fs = new FileStream(_cachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (fs.Length is <= 0 or > MaxCacheBytes) return;
                var model = JsonSerializer.Deserialize<CacheFileModel>(fs, ReadOptions);
                if (model == null || model.Version != CacheVersion || model.Generation is < 0 or int.MaxValue) return;

                _generation = model.Generation;
                foreach (var (path, entry) in model.Pbtxt)
                    if (!string.IsNullOrEmpty(path) && entry != null && entry.Len >= 0 && entry.MtimeTicks >= 0)
                        _pbtxt[path] = entry;
                foreach (var (path, entry) in model.Rel)
                    if (!string.IsNullOrEmpty(path) && entry != null && entry.Len >= 0 && entry.MtimeTicks >= 0
                        && !string.IsNullOrEmpty(entry.SummaryHash))
                        _rel[path] = entry;
                foreach (var (path, entry) in model.Refs)
                    if (!string.IsNullOrEmpty(path) && entry != null && entry.Len >= 0 && entry.MtimeTicks >= 0
                        && !string.IsNullOrEmpty(entry.SummaryHash) && entry.Targets != null
                        && Array.TrueForAll(entry.Targets, static id => IsUuid(id.AsSpan())))
                        _refs[path] = entry;
            }
            catch (Exception ex) when (IsCacheFailure(ex))
            {
                // Do not log cache contents, paths or identifiers.
                Trace.TraceWarning("Preview cache unavailable; recomputing ({0}).", ex.GetType().Name);
            }
            finally
            {
                // Publish once the entire read is complete, even for an ordinary cache miss.
                _loaded = true;
            }
        }
    }

    public int BeginScanGeneration()
    {
        EnsureLoaded();
        return Interlocked.Increment(ref _generation);
    }

    public void ClearInMemory()
    {
        lock (_ioLock)
        {
            _pbtxt.Clear();
            _rel.Clear();
            _refs.Clear();
            _loaded = true;
            _dirty = false;
        }
    }

    public bool TryGetVerifiedRefs(string dbPath, long fileLen, long mtimeUtcTicks, string summaryHash, int gen, out string[] targets)
    {
        if (_refs.TryGetValue(dbPath, out var entry)
            && entry != null
            && entry.Targets != null
            && entry.Len == fileLen
            && entry.MtimeTicks == mtimeUtcTicks
            && string.Equals(entry.SummaryHash, summaryHash, StringComparison.Ordinal))
        {
            entry.Gen = gen;
            targets = entry.Targets;
            return true;
        }
        targets = [];
        return false;
    }

    public void SetVerifiedRefs(string dbPath, long fileLen, long mtimeUtcTicks, string summaryHash, string[] targets, int gen)
    {
        _refs[dbPath] = new CachedRefEntry
        {
            Len = fileLen,
            MtimeTicks = mtimeUtcTicks,
            SummaryHash = summaryHash,
            Targets = targets,
            Gen = gen
        };
        _dirty = true;
    }

    public bool TryGetRelationOk(string dbPath, long fileLen, long mtimeUtcTicks, string summaryHash, int gen)
    {
        if (_rel.TryGetValue(dbPath, out var entry)
            && entry != null
            && entry.Len == fileLen
            && entry.MtimeTicks == mtimeUtcTicks
            && string.Equals(entry.SummaryHash, summaryHash, StringComparison.Ordinal))
        {
            entry.Gen = gen;
            return true;
        }
        return false;
    }

    public void SetRelationOk(string dbPath, long fileLen, long mtimeUtcTicks, string summaryHash, int gen)
    {
        _rel[dbPath] = new CachedRelation
        {
            Len = fileLen,
            MtimeTicks = mtimeUtcTicks,
            SummaryHash = summaryHash,
            Gen = gen
        };
        _dirty = true;
    }

    public bool TryGetPbtxt(string path, long fileLen, long mtimeUtcTicks, int gen, out PbtxtFlags flags)
    {
        if (_pbtxt.TryGetValue(path, out var entry)
            && entry != null
            && entry.Len == fileLen
            && entry.MtimeTicks == mtimeUtcTicks)
        {
            entry.Gen = gen;
            flags = new PbtxtFlags(entry.ArchivedTrue, entry.ArchivedFalse, entry.PinnedTrue, entry.StarredTrue, entry.Title ?? "");
            return true;
        }

        flags = default;
        return false;
    }

    public PbtxtFlags ParseAndCachePbtxt(string path, long fileLen, long mtimeUtcTicks, int gen, bool bypassReadCache)
    {
        if (!bypassReadCache && TryGetPbtxt(path, fileLen, mtimeUtcTicks, gen, out var hit))
            return hit;

        string txt;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8))
            txt = sr.ReadToEnd();

        bool archivedTrue = ArchivedTrueRegex.IsMatch(txt);
        bool archivedFalse = ArchivedFalseRegex.IsMatch(txt);
        bool pinnedTrue = PinnedTrueRegex.IsMatch(txt);
        bool starredTrue = StarredTrueRegex.IsMatch(txt);
        string title = "";
        var m = TitleRegex.Match(txt);
        if (m.Success)
            title = UnescapePbtxtString(m.Groups[1].Value);

        _pbtxt[path] = new CachedPbtxt
        {
            Len = fileLen,
            MtimeTicks = mtimeUtcTicks,
            ArchivedTrue = archivedTrue,
            ArchivedFalse = archivedFalse,
            PinnedTrue = pinnedTrue,
            StarredTrue = starredTrue,
            Title = title,
            Gen = gen
        };
        _dirty = true;
        return new PbtxtFlags(archivedTrue, archivedFalse, pinnedTrue, starredTrue, title);
    }

    public void SaveIfDirty(int currentGen, bool pruneStale)
    {
        if (!_dirty) return;
        lock (_ioLock)
        {
            if (!_dirty) return;
            _dirty = false;

            try
            {
                if (pruneStale)
                {
                    int minGen = currentGen - 4;
                    foreach (var kv in _pbtxt)
                    {
                        if (kv.Value == null || kv.Value.Gen < minGen)
                            _pbtxt.TryRemove(kv.Key, out _);
                    }
                    foreach (var kv in _rel)
                    {
                        if (kv.Value == null || kv.Value.Gen < minGen)
                            _rel.TryRemove(kv.Key, out _);
                    }
                    foreach (var kv in _refs)
                    {
                        if (kv.Value == null || kv.Value.Gen < minGen)
                            _refs.TryRemove(kv.Key, out _);
                    }
                }

                SafeDeleter.CheckAncestors(_cachePath);
                string? dir = Path.GetDirectoryName(_cachePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var model = new CacheFileModel
                {
                    Version = CacheVersion,
                    Generation = currentGen,
                    Pbtxt = new Dictionary<string, CachedPbtxt>(_pbtxt, PlatformPaths.PathComparer),
                    Rel = new Dictionary<string, CachedRelation>(_rel, PlatformPaths.PathComparer),
                    Refs = new Dictionary<string, CachedRefEntry>(_refs, PlatformPaths.PathComparer),
                };

                Publish(model);
            }
            catch (Exception ex) when (IsCacheFailure(ex))
            {
                // Leave the in-memory results usable and retry on the next preview save.
                _dirty = true;
                Trace.TraceWarning("Preview cache save postponed ({0}).", ex.GetType().Name);
            }
        }
    }

    private void Publish(CacheFileModel model)
    {
        // Use the same directory for a single rename. Never overwrite another writer's
        // temporary file, nor remove anything we did not create ourselves.
        string temp = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768))
            {
                created = true;
                JsonSerializer.Serialize(fs, model);
                if (fs.Length > MaxCacheBytes)
                {
                    // Keep this oversized generation in memory only. A future update
                    // may prune entries and make it eligible for persistence again.
                    Trace.TraceWarning("Preview cache exceeds the persistence limit.");
                    return;
                }
                fs.Flush(flushToDisk: true);
            }
            SafeDeleter.CheckAncestors(_cachePath);
            File.Move(temp, _cachePath, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
            {
                SafeDeleter.CheckAncestors(temp);
                File.Delete(temp);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsUuid(ReadOnlySpan<char> s)
    {
        if (s.Length != 36) return false;
        if (s[8] != '-' || s[13] != '-' || s[18] != '-' || s[23] != '-') return false;

        for (int i = 0; i < 36; i++)
        {
            if (i == 8 || i == 13 || i == 18 || i == 23) continue;
            char c = s[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    internal static string UnescapePbtxtString(string raw)
    {
        if (!raw.Contains('\\')) return raw;
        var bytes = new List<byte>(raw.Length * 2);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length)
            {
                char n = raw[i + 1];
                if (n >= '0' && n <= '7' && i + 3 < raw.Length
                    && raw[i + 2] >= '0' && raw[i + 2] <= '7'
                    && raw[i + 3] >= '0' && raw[i + 3] <= '7')
                {
                    int oct = (n - '0') * 64 + (raw[i + 2] - '0') * 8 + (raw[i + 3] - '0');
                    bytes.Add((byte)oct);
                    i += 3;
                    continue;
                }
                i++;
                byte b = n switch
                {
                    'n' => (byte)'\n',
                    'r' => (byte)'\r',
                    't' => (byte)'\t',
                    '"' => (byte)'"',
                    '\\' => (byte)'\\',
                    _ => (byte)n
                };
                bytes.Add(b);
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
