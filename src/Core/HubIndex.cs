using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AntigravityCleaner;

// Windows desktop 2.41.1 stores a second map of summaries. Only whole map
// entries can be omitted. Retained entries are copied verbatim, never re-encoded.
internal sealed class HubIndex
{
    internal Dictionary<string,string> Summaries { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> Markers { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal string? Digest { get; private set; }
    private int _length;
    internal bool Exists => Digest != null;
    internal bool Contains(string id) => Summaries.ContainsKey(id) || Markers.Contains(id);
    private const int Limit = 256 * 1024 * 1024;

    private static uint Integer(ReadOnlySpan<byte> data, ref int at)
    {
        uint value = 0;
        for (int shift = 0; shift <= 28 && at < data.Length; shift += 7)
        {
            byte b = data[at++];
            if (shift == 28 && b > 15 || shift > 0 && b == 0) break;
            value |= (uint)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw new InvalidDataException("辅助索引整数异常");
    }

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, ref int at)
    {
        uint size = Integer(data, ref at);
        if (size == 0 || size > data.Length - at) throw new InvalidDataException("辅助索引长度异常");
        var part = data.Slice(at, (int)size);
        at += (int)size;
        return part;
    }

    // Only a successful full parse establishes an expected digest. Rechecking those exact
    // bytes needs no new map or per-row hashes. Never accept a timestamp or length match alone.
    internal bool MatchesFile(string path, bool shared = false)
    {
        SafeDeleter.CheckAncestors(path);
        if (!SafeDeleter.TryAttributes(path, out var attrs)) return !Exists;
        if (Digest == null || (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return false;
        var access = shared ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, access, bufferSize: 1);
        var expected = Convert.FromHexString(Digest);
        if (!MatchesContent(file, _length, expected)) return false;
        if (!shared) return true;
        // A shared reader must reopen the *path* and verify it a second time, even on a match.
        SafeDeleter.CheckAncestors(path);
        using var current = new FileStream(path, FileMode.Open, FileAccess.Read, access, bufferSize: 1);
        return MatchesContent(current, _length, expected, checkEnd: true);
    }

    private static bool MatchesContent(FileStream file, int length, ReadOnlySpan<byte> expected, bool checkEnd = false)
    {
        if (length is <= 0 or > Limit || file.Length != length) return false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(length, 128 * 1024));
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int remaining = length; remaining > 0;)
            {
                var chunk = buffer.AsSpan(0, Math.Min(remaining, buffer.Length));
                file.ReadExactly(chunk);
                hash.AppendData(chunk);
                remaining -= chunk.Length;
            }
            Span<byte> current = stackalloc byte[32];
            hash.GetHashAndReset(current);
            return (!checkEnd || file.ReadByte() == -1) && file.Length == length && current.SequenceEqual(expected);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal static HubIndex Read(string path, HashSet<string>? exclude = null, Stream? output = null, bool shared = false)
    {
        var result = new HubIndex();
        SafeDeleter.CheckAncestors(path);
        if (!SafeDeleter.TryAttributes(path, out _)) return result;
        var access = shared ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, access);
        long length = file.Length;
        if (length is 0 or > Limit) throw new InvalidDataException("辅助索引过大");
        byte[] data = new byte[length];
        file.ReadExactly(data);
        Span<byte> digestBuf = stackalloc byte[32];
        SHA256.HashData(data, digestBuf);
        result.Digest = Convert.ToHexString(digestBuf);
        result._length = data.Length;
        if (shared)
        {
            SafeDeleter.CheckAncestors(path);
            using var current = new FileStream(path, FileMode.Open, FileAccess.Read, access, bufferSize: 1);
            if (!MatchesContent(current, data.Length, digestBuf, checkEnd: true))
                throw new IOException("辅助索引正在变化");
        }
        int pos = 0;
        Span<char> idChars = stackalloc char[36];
        Span<byte> rowSha = stackalloc byte[32];
        while (pos < data.Length)
        {
            int start = pos;
            byte key = data[pos++];
            var row = Slice(data, ref pos);
            int i = 1;
            if (key is not (10 or 18) || row[0] != 10) throw new InvalidDataException("未知辅助索引字段");
            var idBytes = Slice(row, ref i);
            if (idBytes.Length != 36 || Encoding.ASCII.GetChars(idBytes, idChars) != 36
                || !Guid.TryParseExact(idChars, "D", out var guid)
                || guid == Guid.Empty || i == row.Length) throw new InvalidDataException("辅助索引 ID 异常");
            string id = guid.ToString("D");
            byte type = row[i++];
            if (key == 10 && type == 18)
            {
                var raw = Slice(row, ref i);
                SHA256.HashData(raw, rowSha);
                if (!result.Summaries.TryAdd(id, Convert.ToHexString(rowSha)))
                    throw new InvalidDataException("辅助索引存在重复 ID");
            }
            else if (key == 18 && type == 16)
            {
                _ = Integer(row, ref i);
                if (!result.Markers.Add(id)) throw new InvalidDataException("辅助索引存在重复标记");
            }
            else throw new InvalidDataException("辅助索引格式不匹配");
            if (i != row.Length) throw new InvalidDataException("辅助索引含未知内容");
            if (output != null && (key != 10 || exclude?.Contains(id) != true))
                output.Write(data, start, pos - start);
        }
        return result;
    }
}

public sealed partial class CleanerEngine
{

    internal sealed class StagedHubCommit(string tempPath, string expectedDigest) : IDisposable
    {
        public string TempPath { get; } = tempPath;
        public string ExpectedDigest { get; } = expectedDigest;
        public void Dispose()
        {
            // Do not unlink a replacement supplied by another process.
            try
            {
                SafeDeleter.CheckAncestors(TempPath);
                Perf.FastFs.DeleteFileHandleBound(TempPath, ExpectedDigest);
            }
            catch (Exception ex) when (IsVerificationFailure(ex)) { }
        }
    }

    private StagedHubCommit? PrepareHubCommit(ScanResult scan, string backup)
    {
        if (!scan.Hub.Exists || scan.TargetConvIdsForDb.Count == 0) return null;
        if ((File.GetAttributes(HubPath) & FileAttributes.ReadOnly) != 0)
            throw new IOException("辅助索引为只读文件，无法更新，已保持原状。");
        var targets = scan.TargetConvIdsForDb;
        using var output = new MemoryStream();
        var current = HubIndex.Read(HubPath, targets, output);
        if (current.Digest != scan.Hub.Digest || targets.Any(id =>
            current.Markers.Contains(id) || !current.Summaries.TryGetValue(id, out var hash)
            || hash != scan.Evidence[id].SummaryHash))
            throw new IOException("辅助索引已变化，保留原文件。");
        if (current.Summaries.Count == targets.Count && current.Markers.Count == 0)
            throw new IOException("禁止将辅助索引清空。");
        string temp = HubPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var staged = new StagedHubCommit(temp, Convert.ToHexString(
            SHA256.HashData(output.GetBuffer().AsSpan(0, checked((int)output.Length)))));
        bool created = false;
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                output.WriteTo(fs);
                fs.Flush(true);
            }
            var after = HubIndex.Read(temp);
            if (after.Digest != staged.ExpectedDigest || after.Summaries.Count != current.Summaries.Count - targets.Count
                || !current.Markers.SetEquals(after.Markers)
                || after.Summaries.Any(pair => targets.Contains(pair.Key)
                    || current.Summaries.GetValueOrDefault(pair.Key) != pair.Value)
                || !current.MatchesFile(backup)
                || !current.MatchesFile(HubPath) || ClientStarted())
                throw new IOException("辅助索引校验失败，保留原文件。");
            return staged;
        }
        catch
        {
            if (created) staged.Dispose();
            throw;
        }
    }

    private void FinalizeHubCommit(StagedHubCommit? staged, HubIndex original)
    {
        if (staged == null) return;
        // SQLite has committed. Never overwrite a newly arrived Hub or
        // install an unapproved temporary file. Keep the interruption marker.
        if (ClientStarted() || BackupDigest(staged.TempPath) != staged.ExpectedDigest
            || BackupDigest(HubPath) != original.Digest)
            throw new IOException("SQLite 已提交，辅助索引或暂存文件已变化，停止替换。");
        File.Replace(staged.TempPath, HubPath, null);
        if (HubIndex.Read(HubPath).Digest != staged.ExpectedDigest)
            throw new IOException("辅助索引写入后校验失败");
    }
}
