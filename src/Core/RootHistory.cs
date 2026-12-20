using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AntigravityCleaner.Perf;

namespace AntigravityCleaner;

public sealed partial class CleanerEngine
{
    // No titles, prompts, raw identifiers, paths or deletion authorizations are persisted.
    private sealed record Witness(long LastPresent, long FirstAbsent, string? Evidence = null,
        string? Members = null, long LastSample = 0, int Samples = 0, long Revision = 0);
    internal Func<long>? TestHistoryTime { get; set; }
    private const int HistoryLimit = 32 * 1024 * 1024;
    private static string Key(string s, bool ignoreCase = true)
    {
        int len = s.Length;
        Span<char> lower = len <= 256 ? stackalloc char[len] : new char[len];
        if (ignoreCase) MemoryExtensions.ToLowerInvariant(s.AsSpan(), lower);
        int maxBytes = Encoding.UTF8.GetMaxByteCount(len);
        Span<byte> utf8 = maxBytes <= 512 ? stackalloc byte[maxBytes] : new byte[maxBytes];
        int actual = Encoding.UTF8.GetBytes(ignoreCase ? lower : s.AsSpan(), utf8);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8[..actual], hash);
        return Convert.ToHexString(hash);
    }
    private string NormalizedAgyDir => Path.GetFullPath(AgyDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    private string NormalizedAgyKey => Key(NormalizedAgyDir, OperatingSystem.IsWindows())[..16];
    // A missing file is different from an unreadable existing file.
    private static Dictionary<string, Witness> ReadHistory(string path)
    {
        SafeDeleter.CheckAncestors(path);
        if (!FastFs.TryGetPathInfoStrict(path, out var info)) return new();
        if (info.IsDirectory || info.IsReparsePoint || info.Size is <= 0 or > HistoryLimit)
            throw new InvalidDataException("本地观测记录不可用。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != info.Size) throw new IOException("观测记录正在更新。");
        var entries = JsonSerializer.Deserialize<Dictionary<string, Witness>>(stream, HistoryJson)
            ?? throw new InvalidDataException("本地观测记录格式不可用。");
        if (entries.Values.Any(entry => entry is null))
            throw new InvalidDataException("本地观测记录缺少成员。");
        return entries;
    }

    private static readonly JsonSerializerOptions HistoryJson = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private void ObserveRoots(ScanSnapshot snap, ScanResult scan, bool persist)
    {
        if (scan.ObservationLimited) return;
        try
        {
            string file = Path.Combine(SelfDir, "cache", "root-history-" + NormalizedAgyKey + ".json");
            UpdateWitnesses(snap, scan, file, persist);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or JsonException or InvalidDataException)
        {
            scan.HistoryUnavailable = true;
        }
    }

    private void UpdateWitnesses(ScanSnapshot snap, ScanResult scan, string file, bool persist)
    {
        var previous = ReadHistory(file);
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!persist && scan.MissingRoots.Count == 0)
            return;

        long now = TestHistoryTime?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Second-resolution display timestamps can collide on a fast return.
        // Guarantee strict monotonicity against any previous entry's revision even under clock jitter.
        long maxPriorRev = 0;
        foreach (var prev in previous.Values)
        {
            if (prev != null && prev.Revision > maxPriorRev) maxPriorRev = prev.Revision;
        }
        long nextMinRev = maxPriorRev == long.MaxValue ? long.MaxValue : maxPriorRev + 1;
        long revision = Math.Max(DateTime.UtcNow.Ticks, nextMinRev);
        var next = new Dictionary<string,Witness>();
        var missing = scan.MissingRoots.ToDictionary(g => g.RootId, StringComparer.OrdinalIgnoreCase);
        var rows = persist ? snap.Records.Values : scan.MissingRoots.SelectMany(g => g.MemberIds)
            .Where(snap.Records.ContainsKey).Select(id => snap.Records[id]);
        foreach (var row in rows)
        {
            if (row.Relation is not { } r || (r.ParentId == null && r.WorkflowStep == null)
                || row.RelationError != null || row.SummaryHash == null || !snap.DiskDbUuids.Contains(row.ConvId)
                || row.SummaryHash != snap.Hub.Summaries.GetValueOrDefault(row.ConvId)
                || snap.UnsafeIds.Contains(row.ConvId) || row.Archived || row.Pinned || row.Starred
                || !TryResolveRoot(snap.Records, snap.ParentLinks, row, out var root, resolved)) continue;
            string key = Key(root + "/" + row.ConvId);
            string evidence = Key(r.ParentId + "/" + row.SummaryHash + "/" + LastActivity(snap, row)?.Ticks);
            if (snap.Records.TryGetValue(root, out var top))
            {
                if (top.InSummaries && top.NestingDepth == 0 && top.RelationError == null
                    && !top.Archived && !top.Pinned && !top.Starred
                    && top.SummaryHash != null && top.SummaryHash == snap.Hub.Summaries.GetValueOrDefault(root)
                    && !snap.UnsafeIds.Contains(root) && snap.DiskDbUuids.Contains(root))
                    next[key] = new(now, 0, evidence, Revision: revision);
                continue;
            }
            if (!missing.TryGetValue(root, out var group) || snap.Hub.Contains(root)
                || !previous.TryGetValue(key, out var old) || old == null
                || old.Evidence != evidence || old.LastPresent <= 0 || old.FirstAbsent < 0
                || old.LastSample < old.FirstAbsent
                || (old.FirstAbsent != 0 && (old.FirstAbsent < old.LastPresent || old.Members != group.MembersHash
                    || old.Samples < 1 || old.Samples > 1 + (old.LastSample - old.FirstAbsent) / 86400))
                || (old.FirstAbsent == 0 && (old.Samples != 0 || old.LastSample != 0))) continue;

            // Transient clock rollback: preserve valid disk history unchanged instead of wiping it,
            // while never advancing absent samples until the clock catches up.
            if (old.LastPresent > now || old.LastSample > now || (old.FirstAbsent > 0 && old.FirstAbsent > now))
            {
                next[key] = old;
                continue;
            }

            // Display-only rescans never advance the clock or add an observation.
            next[key] = old.FirstAbsent == 0
                ? old with { FirstAbsent = now, Members = group.MembersHash, LastSample = now, Samples = 1 }
                : persist && now - old.LastSample >= 86400
                    ? old with { LastSample = now, Samples = old.Samples + 1 } : old;
        }
        if (persist)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(next, HistoryJson);
            if (bytes.Length > HistoryLimit) throw new IOException("本地观测记录超过容量上限。");
            SavePrivateBytes(file, bytes);
        }
        foreach (var group in scan.MissingRoots)
        {
            // A single witnessed child must never lend its history to other members.
            var members = new List<Witness>();
            foreach (string id in group.MemberIds)
                if (next.TryGetValue(Key(group.RootId + "/" + id), out var w)
                    && w.Members == group.MembersHash
                    && w.LastPresent <= now && w.LastSample <= now
                    && (w.FirstAbsent == 0 || w.FirstAbsent <= now))
                    members.Add(w);
            if (members.Count == 0 || members.Count != group.Children) continue;
            group.MissingSamples = members.Min(x => x.Samples);
            group.LastPresentRevision = members.Max(x => x.Revision);
            group.LastPresentUtc = DateTimeOffset.FromUnixTimeSeconds(members.Min(x => x.LastPresent));
            group.FirstMissingUtc = DateTimeOffset.FromUnixTimeSeconds(members.Max(x => x.FirstAbsent));
            group.LastMissingUtc = DateTimeOffset.FromUnixTimeSeconds(members.Min(x => x.LastSample));
            group.Observation = group.MissingSamples >= 2 ? "absent-again" : "disappeared";
        }
    }

    private static void SavePrivateFile(string path, object state, bool replace = true)
        => SavePrivateBytes(path, JsonSerializer.SerializeToUtf8Bytes(state), replace);

    private static void SavePrivateBytes(string path, byte[] utf8Bytes, bool replace = true)
    {
        SafeDeleter.CheckAncestors(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(utf8Bytes, 0, utf8Bytes.Length);
            file.Flush(true);
        }
        try { File.Move(temp, path, replace); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
