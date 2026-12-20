using System.Buffers.Text;

namespace AntigravityCleaner;

// A workflow root is ownership evidence, not an ordinary direct-parent link.
// Never manufacture a depth or write a derived edge back to Antigravity.
internal readonly record struct ConversationRelation(string? ParentId, string RootId, int? WorkflowStep);

// Read only the validated wire paths for this format. Unknown fields are skipped,
// never searched for UUID substrings. Bounds apply before and after SQLite extraction.
internal static class ConversationMetadata
{
    internal const int MaxBytes = 4 * 1024 * 1024;

    // Desktop 2.41.1 raw_summary 15.4. Absence is not an "unarchive"
    // instruction. Reject duplicate, mistyped and unknown flag values.
    internal static bool TryReadArchive(ReadOnlySpan<byte> summary, out bool archived)
    {
        archived = false;
        if (summary.IsEmpty || summary.Length > MaxBytes ||
            !Find(summary, 15, 2, out var flags, out _, allowEmpty: true) ||
            !Find(flags, 4, 0, out _, out var flag) || flag is > 1) return false;
        archived = flag == 1;
        return true;
    }

    internal static bool TryRead(ReadOnlySpan<byte> bytes, bool summary, out ConversationRelation result)
    {
        result = default;
        if (bytes.IsEmpty || bytes.Length > MaxBytes) return false;
        if (summary)
        {
            if (!Find(bytes, 17, 2, out var metadata, out _) || metadata.IsEmpty) return false;
            bytes = metadata;
        }

        if (!Find(bytes, 6, 2, out var rootBytes, out _) || !ReadId(rootBytes, out var root)
            || !Find(bytes, 5, 2, out var parentBytes, out _)
            || !Find(bytes, 12, 2, out var workflow, out _)) return false;

        string? parent = null;
        if (!parentBytes.IsEmpty)
        {
            if (!ReadId(parentBytes, out var id)) return false;
            parent = id;
        }

        int? step = null;
        if (!workflow.IsEmpty)
        {
            if (parent != null || !Find(workflow, 3, 0, out _, out var kind) || kind != 1
                || !Find(workflow, 1, 2, out var origin, out _) || origin.IsEmpty
                || !Find(origin, 1, 2, out var repeat, out _) || !ReadId(repeat, out var owner)
                || root != owner || !Find(origin, 2, 0, out _, out var index)
                || index is null or > int.MaxValue) return false;
            step = (int)index.Value;
        }
        result = new(parent, root, step);
        return true;
    }

    // Desktop 2.41.1 type 22. Only a reference for preservation, never a deletion edge.
    internal static bool TryReadReference(ReadOnlySpan<byte> bytes, out string id)
    {
        id = "";
        return bytes.Length is > 0 and <= MaxBytes
            && Find(bytes, 1, 2, out var token, out _) && ReadId(token, out _)
            && Find(bytes, 6, 2, out var candidate, out _) && ReadId(candidate, out id);
    }

    private static bool ReadId(ReadOnlySpan<byte> bytes, out string id)
    {
        id = "";
        if (bytes.Length != 36 || !Utf8Parser.TryParse(bytes, out Guid guid, out int used, 'D')
            || used != 36 || guid == Guid.Empty) return false;
        id = guid.ToString("D");
        return true;
    }

    // An absent field is distinct from malformed, empty, duplicated or mistyped.
    // No recursive decoding, even for arbitrary nested length-delimited fields.
    private static bool Find(ReadOnlySpan<byte> input, uint field, int wire,
        out ReadOnlySpan<byte> data, out ulong? value, bool allowEmpty = false)
    {
        data = default;
        value = null;
        bool found = false;
        while (!input.IsEmpty)
        {
            if (!Varint(ref input, out var key) || key is < 8 or > uint.MaxValue) return false;
            int type = (int)(key & 7);
            bool match = key >> 3 == field;
            if (match && (found || type != wire)) return false;
            found |= match;
            int length;
            switch (type)
            {
                case 0:
                    if (!Varint(ref input, out var number)) return false;
                    if (match) value = number;
                    continue;
                case 1: length = 8; break;
                case 2:
                    if (!Varint(ref input, out var size) || size > (ulong)input.Length) return false;
                    length = (int)size;
                    break;
                case 5: length = 4; break;
                default: return false;
            }
            if (length > input.Length || (match && length == 0 && !allowEmpty)) return false;
            if (match) data = input[..length];
            input = input[length..];
        }
        return true;
    }

    private static bool Varint(ref ReadOnlySpan<byte> input, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift <= 63 && !input.IsEmpty; shift += 7)
        {
            byte b = input[0];
            input = input[1..];
            if (shift == 63 && b > 1) return false;
            value |= (ulong)(b & 127) << shift;
            if ((b & 128) == 0) return shift == 0 || b != 0;
        }
        return false;
    }
}
