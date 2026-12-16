namespace Shima.Core;

public sealed partial class AgyUsageReader
{
    private const int MaxContextCategoryEntries = 32;

    /// <summary>
    /// Isolates decoding of <c>ChatModel.field 9 -> field 10</c> (context window stats) from the rest of
    /// <c>ChatModel</c>. Wire-format drift inside field 9 yields <c>null</c> without breaking model/usage parsing.
    /// </summary>
    internal static AgyContextWindowSnapshot? TryDecodeChatModelField9Context(ReadOnlySpan<byte> field9Bytes)
    {
        var offset = 0;
        AgyContextWindowSnapshot? found = null;

        while (offset < field9Bytes.Length)
        {
            if (!TryReadVarint(field9Bytes, ref offset, out var tag)) return found;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return found;

            if (fieldNumber == 10 && wireType == 2)
            {
                if (!TryReadBytes(field9Bytes, ref offset, out var statsBytes)) return found;
                var decoded = TryDecodeContextWindowStats(statsBytes);
                if (decoded is not null)
                    found = decoded;
            }
            else
            {
                if (!SkipField(field9Bytes, ref offset, wireType)) return found;
            }
        }

        return found;
    }

    internal static AgyContextWindowSnapshot? TryDecodeContextWindowStats(ReadOnlySpan<byte> data)
    {
        var offset = 0;
        var hasUsed = false;
        long usedTokens = 0;
        var hasMax = false;
        long maxContextTokens = 0;
        Dictionary<AgyContextCategoryKind, (bool IsInstructions, long Tokens)>? categoryMap = null;

        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return null;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return null;

            if (fieldNumber == 1 && wireType == 0)
            {
                if (!TryReadVarint(data, ref offset, out var rawUsed)) return null;
                if (rawUsed <= (ulong)long.MaxValue)
                {
                    usedTokens = (long)rawUsed;
                    hasUsed = true;
                }
            }
            else if (fieldNumber == 4 && wireType == 0)
            {
                if (!TryReadVarint(data, ref offset, out var rawMax)) return null;
                if (rawMax <= (ulong)long.MaxValue)
                {
                    maxContextTokens = (long)rawMax;
                    hasMax = true;
                }
            }
            else if (fieldNumber == 3 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var breakdownBytes)) return null;
                DecodeContextBreakdown(breakdownBytes, ref categoryMap);
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return null;
            }
        }

        if (!hasMax || maxContextTokens <= 0)
            return null;

        AgyContextCategorySlice[] categories = [];
        long categorySum = 0;
        if (categoryMap is { Count: > 0 })
        {
            var list = new List<AgyContextCategorySlice>(categoryMap.Count);
            foreach (var kv in categoryMap)
            {
                if (kv.Value.Tokens <= 0) continue;
                categorySum = AddTokensSaturating(categorySum, kv.Value.Tokens);
                list.Add(new AgyContextCategorySlice(kv.Key, kv.Value.IsInstructions, kv.Value.Tokens));
            }

            if (list.Count > 0)
            {
                list.Sort(static (a, b) =>
                {
                    var cmp = b.Tokens.CompareTo(a.Tokens);
                    return cmp != 0 ? cmp : ((int)a.Kind).CompareTo((int)b.Kind);
                });
                categories = [.. list];
            }
        }

        if (!hasUsed)
        {
            if (categorySum <= 0)
                return null;
            usedTokens = categorySum;
        }

        if (usedTokens < 0)
            return null;

        return new AgyContextWindowSnapshot(
            UsedTokens: usedTokens,
            MaxContextTokens: maxContextTokens,
            Categories: categories,
            SampledAtMs: 0L);
    }

    private static void DecodeContextBreakdown(
        ReadOnlySpan<byte> data,
        ref Dictionary<AgyContextCategoryKind, (bool IsInstructions, long Tokens)>? categoryMap)
    {
        var offset = 0;
        var entryCount = 0;

        while (offset < data.Length && entryCount < MaxContextCategoryEntries)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return;

            if (fieldNumber == 1 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var entryBytes)) return;
                entryCount++;
                if (TryDecodeContextBreakdownEntry(entryBytes, out var kind, out var isInstructions, out var tokens)
                    && tokens > 0)
                {
                    categoryMap ??= [];
                    if (categoryMap.TryGetValue(kind, out var existing))
                    {
                        var nextTokens = AddTokensSaturating(existing.Tokens, tokens);
                        categoryMap[kind] = (existing.IsInstructions || isInstructions, nextTokens);
                    }
                    else
                    {
                        categoryMap[kind] = (isInstructions, tokens);
                    }
                }
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return;
            }
        }
    }

    private static bool TryDecodeContextBreakdownEntry(
        ReadOnlySpan<byte> data,
        out AgyContextCategoryKind kind,
        out bool isInstructions,
        out long tokens)
    {
        kind = AgyContextCategoryKind.Other;
        isInstructions = false;
        tokens = 0;

        var offset = 0;
        var nameStart = -1;
        var nameLen = 0;
        var hasTokens = false;

        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 1 && wireType == 2)
            {
                if (!TryReadLengthRange(data, ref offset, out var start, out var len)) return false;
                if (nameStart < 0)
                {
                    nameStart = start;
                    nameLen = len;
                }
            }
            else if (fieldNumber == 3 && wireType == 0)
            {
                if (!TryReadVarint(data, ref offset, out var flag)) return false;
                isInstructions = flag == 1UL;
            }
            else if (fieldNumber == 4 && wireType == 0)
            {
                if (!TryReadVarint(data, ref offset, out var rawTokens)) return false;
                if (rawTokens <= (ulong)long.MaxValue)
                {
                    tokens = (long)rawTokens;
                    hasTokens = true;
                }
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return false;
            }
        }

        if (!hasTokens || tokens <= 0)
            return false;

        var nameUtf8 = nameStart >= 0 ? data.Slice(nameStart, nameLen) : ReadOnlySpan<byte>.Empty;
        kind = ClassifyContextCategory(nameUtf8, isInstructions);
        return true;
    }

    internal static AgyContextCategoryKind ClassifyContextCategory(ReadOnlySpan<byte> nameUtf8, bool isInstructions)
    {
        nameUtf8 = TrimAsciiWhitespace(nameUtf8);
        if (nameUtf8.IsEmpty)
            return isInstructions ? AgyContextCategoryKind.OtherInstructions : AgyContextCategoryKind.Other;

        if (EqualsAsciiIgnoreCase(nameUtf8, "Chat Messages"u8)) return AgyContextCategoryKind.ChatMessages;
        if (EqualsAsciiIgnoreCase(nameUtf8, "System Prompt"u8)) return AgyContextCategoryKind.SystemPrompt;
        if (EqualsAsciiIgnoreCase(nameUtf8, "Tools"u8)) return AgyContextCategoryKind.Tools;
        if (EqualsAsciiIgnoreCase(nameUtf8, "Mcp Tools"u8)) return AgyContextCategoryKind.McpTools;
        if (EqualsAsciiIgnoreCase(nameUtf8, "Skills"u8)) return AgyContextCategoryKind.Skills;
        if (EqualsAsciiIgnoreCase(nameUtf8, "Rules"u8)) return AgyContextCategoryKind.Rules;
        if (EqualsAsciiIgnoreCase(nameUtf8, "Subagents"u8)) return AgyContextCategoryKind.Subagents;
        if (EqualsAsciiIgnoreCase(nameUtf8, "Plugins"u8)) return AgyContextCategoryKind.Plugins;

        return isInstructions ? AgyContextCategoryKind.OtherInstructions : AgyContextCategoryKind.Other;
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        var start = 0;
        var end = span.Length;
        while (start < end && span[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            start++;
        while (end > start && span[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            end--;
        return span[start..end];
    }

    private static long AddTokensSaturating(long a, long b) =>
        a <= long.MaxValue - b ? a + b : long.MaxValue;

    private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            var ca = a[i];
            var cb = b[i];
            if (ca == cb) continue;
            if ((uint)(ca - 'A') <= ('Z' - 'A')) ca = (byte)(ca + 32);
            if ((uint)(cb - 'A') <= ('Z' - 'A')) cb = (byte)(cb + 32);
            if (ca != cb) return false;
        }
        return true;
    }
}
