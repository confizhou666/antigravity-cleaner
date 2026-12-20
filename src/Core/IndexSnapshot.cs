using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using AntigravityCleaner.Perf;
using static System.Buffers.Binary.BinaryPrimitives;

namespace AntigravityCleaner;

// Private read-only view of a live WAL database. SQLite may rebuild shared memory
// next to the COPY. Execution, backup and write transactions always use the source.
internal sealed class IndexSnapshot : IDisposable
{
    private readonly DirectoryInfo _dir;
    internal string Database { get; }
    private IndexSnapshot()
    {
        _dir = Directory.CreateTempSubdirectory("agc-view-");
        Database = Path.Combine(_dir.FullName, "index.db");
    }

    internal static IndexSnapshot Capture(string source)
    {
        SafeDeleter.CheckAncestors(source);
        for (int attempt = 0; ; attempt++)
        {
            var copy = new IndexSnapshot();
            try
            {
                copy.CopyStable(source);
                ValidateWal(copy.Database);
                return copy;
            }
            catch (IOException) when (attempt < 2)
            {
                copy.Dispose();
                Thread.Sleep(30);
            }
            catch { copy.Dispose(); throw; }
        }
    }

    private static (long Length, long Stamp) Stamp(string file)
    {
        if (!FastFs.TryGetPathInfoStrict(file, out var info)) return (-1, 0);
        if (info.IsDirectory || info.IsReparsePoint)
            throw new IOException("索引路径异常");
        return (info.Size, info.LastWriteUtcTicks);
    }

    private static FileStream Shared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);

    private void CopyStable(string source)
    {
        var wal = source + "-wal";
        var before = (Stamp(source), Stamp(wal));
        if (before.Item1.Length <= 0 || Stamp(source + "-journal").Length >= 0)
            throw new IOException("汇总库不可用或存在回滚日志");

        Span<byte> dbDigest = stackalloc byte[32];
        Span<byte> walDigest = stackalloc byte[32];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (string suffix in new[] { "", "-wal" })
            {
                long expected = (suffix.Length == 0 ? before.Item1 : before.Item2).Length;
                if (expected <= 0) continue;
                using var src = Shared(source + suffix);
                using var dst = new FileStream(Database + suffix, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
                for (long remaining = expected; remaining > 0;)
                {
                    int n = (int)Math.Min(remaining, buffer.Length);
                    src.ReadExactly(buffer.AsSpan(0, n));
                    inc.AppendData(buffer.AsSpan(0, n));
                    dst.Write(buffer, 0, n);
                    remaining -= n;
                }
                inc.GetHashAndReset(suffix.Length == 0 ? dbDigest : walDigest);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        // A writer can reuse a WAL without changing its size. Re-verify the live source
        // stream directly against the hash computed inline while copying.
        Span<byte> liveDigest = stackalloc byte[32];
        foreach (string suffix in new[] { "", "-wal" })
        {
            if (suffix.Length > 0 && before.Item2.Length <= 0) continue;
            using var original = Shared(source + suffix);
            SHA256.HashData(original, liveDigest);
            if (!liveDigest.SequenceEqual(suffix.Length == 0 ? dbDigest : walDigest))
                throw new IOException("索引内容正在变化");
        }
        if (before != (Stamp(source), Stamp(wal)) || Stamp(source + "-journal").Length >= 0)
            throw new IOException("索引快照不稳定");
    }

    // SQLite can ignore a torn tail and present an older, valid database.
    // Require a complete committed generation (SQLite file format §4).
    internal static void ValidateWal(string database)
    {
        if (Stamp(database + "-journal").Length >= 0) throw new IOException("汇总库存在回滚日志");
        if (Stamp(database + "-wal").Length <= 0) return;
        using var file = Shared(database + "-wal");
        Span<byte> header = stackalloc byte[32];
        file.ReadExactly(header);
        uint magic = ReadUInt32BigEndian(header);
        int size = ReadInt32BigEndian(header[8..]);
        using var db = Shared(database);
        Span<byte> dbHeader = stackalloc byte[20];
        db.ReadExactly(dbHeader);
        int page = ReadUInt16BigEndian(dbHeader[16..]);
        if (magic is not (0x377f0682 or 0x377f0683) || ReadUInt32BigEndian(header[4..]) != 3007000
            || size is < 512 or > 65536 || (size & (size - 1)) != 0 || size != (page == 1 ? 65536 : page)
            || dbHeader[18] != 2 || dbHeader[19] != 2 || (file.Length - 32) % (size + 24) != 0)
            throw new InvalidDataException("WAL 头部或长度异常");
        uint a = 0, b = 0;
        uint Word(ReadOnlySpan<byte> bytes) => magic == 0x377f0682 ? ReadUInt32LittleEndian(bytes) : ReadUInt32BigEndian(bytes);
        void Add(ReadOnlySpan<byte> data)
        {
            for (int i = 0; i < data.Length; i += 8)
            {
                a = unchecked(a + Word(data[i..]) + b);
                b = unchecked(b + Word(data[(i + 4)..]) + a);
            }
        }
        void Check(ReadOnlySpan<byte> checksum)
        {
            if (a != ReadUInt32BigEndian(checksum) || b != ReadUInt32BigEndian(checksum[4..]))
                throw new InvalidDataException("WAL 校验失败");
        }
        Add(header[..24]);
        Check(header[24..]);
        byte[] data = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            Span<byte> frameData = data.AsSpan(0, size);
            Span<byte> frame = stackalloc byte[24];
            bool committed = false, stale = false;
            while (file.Position < file.Length)
            {
                file.ReadExactly(frame);
                file.ReadExactly(frameData);
                if (!frame[8..16].SequenceEqual(header[16..24]))
                {
                    // A WAL reset can leave a suffix of older, checkpointed frames.
                    if (!committed || unchecked((int)(ReadUInt32BigEndian(header[16..]) - ReadUInt32BigEndian(frame[8..]))) <= 0)
                        throw new InvalidDataException("WAL 代次异常");
                    stale = true;
                    continue;
                }
                if (stale || ReadUInt32BigEndian(frame) == 0) throw new InvalidDataException("WAL 页异常");
                Add(frame[..8]);
                Add(frameData);
                Check(frame[16..]);
                committed = ReadUInt32BigEndian(frame[4..]) != 0;
            }
            if (!committed) throw new IOException("WAL 写入尚未完成");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(data);
        }
    }

    public void Dispose()
    {
        SafeDeleter.CheckAncestors(_dir.FullName);
        foreach (string suffix in new[] { "-shm", "-wal", "-journal", "" }) File.Delete(Database + suffix);
        _dir.Delete();
    }
}
