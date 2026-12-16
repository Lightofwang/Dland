using System.Text.Json;

namespace Shima.Core;

public sealed partial class AgyUsageReader
{
    private const int UserInputStepType = 14;
    private const int GenericToolStepType = 132;
    private const int AppliedToolStepStatus = 3;
    private const int MaxChecklistScanRows = 512;
    private const int MaxChecklistItems = 64;

    internal const int TurnBoundaryUnknown = -2;
    internal const int NoUserInputTurnBoundary = -1;

    internal enum ChecklistJsonParseStatus
    {
        InvalidOrUnsupported,
        ExplicitEmpty,
        Valid,
    }

    /// <summary>
    /// Finds the <c>idx</c> of the latest active/delivered <c>CORTEX_STEP_TYPE_USER_INPUT</c>
    /// (<c>step_type = 14</c>) step, ignoring invalid/cleared/canceled/queued entries (statuses 4, 5, 6, 11).
    /// Returns <see cref="NoUserInputTurnBoundary"/> (-1) when the table has no user-input step yet,
    /// or <see cref="TurnBoundaryUnknown"/> (-2) on schema mismatch or transient lock.
    /// </summary>
    internal static unsafe int QueryCurrentTurnStartIdx(nint db, out bool transientError)
    {
        transientError = false;
        nint turnStmt = 0;

        try
        {
            var prepRc = NativeSqlite.PrepareV2(
                db,
                "SELECT idx FROM steps WHERE step_type = 14 AND (status IS NULL OR status NOT IN (4, 5, 6, 11)) ORDER BY idx DESC LIMIT 1",
                -1,
                out turnStmt,
                out _);

            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return TurnBoundaryUnknown;
            }

            if (prepRc != NativeSqlite.SQLITE_OK || turnStmt == 0)
                return TurnBoundaryUnknown;

            var stepRc = NativeSqlite.Step(turnStmt);
            if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return TurnBoundaryUnknown;
            }

            if (stepRc == NativeSqlite.SQLITE_ROW)
                return NativeSqlite.ColumnInt(turnStmt, 0);

            if (stepRc == NativeSqlite.SQLITE_DONE)
                return NoUserInputTurnBoundary;

            transientError = true;
            return TurnBoundaryUnknown;
        }
        finally
        {
            if (turnStmt != 0) _ = NativeSqlite.Finalize(turnStmt);
        }
    }

    /// <summary>
    /// Selectively reads the latest applied <c>update_steps</c> tool call within the current user turn
    /// (<c>idx &gt; turnStartIdx</c>) from an already-opened read-only conversation SQLite handle.
    /// Never scans unrelated <c>step_payload</c> blobs and discards all task titles during zero-DOM
    /// <see cref="Utf8JsonReader"/> parsing.
    /// </summary>
    internal static unsafe AgyTaskChecklistProgress? QueryLatestChecklistProgress(
        nint db,
        out int turnStartIdx,
        out bool transientError)
    {
        transientError = false;
        turnStartIdx = QueryCurrentTurnStartIdx(db, out transientError);
        if (transientError || turnStartIdx == TurnBoundaryUnknown)
            return null;

        nint metaStmt = 0;
        nint payloadStmt = 0;

        try
        {
            var prepRc = NativeSqlite.PrepareV2(
                db,
                "SELECT idx, status, metadata, error_details FROM steps WHERE step_type = 132 AND idx > ?1 ORDER BY idx DESC LIMIT 512",
                -1,
                out metaStmt,
                out _);

            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return null;
            }

            // Minimal or older schemas without step_type / error_details degrade silently.
            if (prepRc != NativeSqlite.SQLITE_OK || metaStmt == 0)
                return null;

            if (NativeSqlite.BindInt(metaStmt, 1, turnStartIdx) != NativeSqlite.SQLITE_OK)
                return null;

            var scanned = 0;
            while (scanned < MaxChecklistScanRows)
            {
                var stepRc = NativeSqlite.Step(metaStmt);
                if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
                {
                    transientError = true;
                    return null;
                }

                if (stepRc != NativeSqlite.SQLITE_ROW)
                    break;

                scanned++;
                var stepIdx = NativeSqlite.ColumnInt(metaStmt, 0);
                var status = NativeSqlite.ColumnType(metaStmt, 1) == NativeSqlite.SQLITE_NULL
                    ? -1
                    : NativeSqlite.ColumnInt(metaStmt, 1);

                var metaPtr = NativeSqlite.ColumnBlob(metaStmt, 2);
                var metaLen = NativeSqlite.ColumnBytes(metaStmt, 2);
                if (metaPtr == 0 || metaLen <= 0) continue;

                var metaSpan = new ReadOnlySpan<byte>((void*)metaPtr, metaLen);
                if (!IsUpdateStepsToolMetadata(metaSpan))
                    continue;

                // In-flight, cancelled, or errored update_steps calls must not overwrite the previous applied snapshot.
                if (status != AppliedToolStepStatus)
                    continue;

                var errType = NativeSqlite.ColumnType(metaStmt, 3);
                if (errType != NativeSqlite.SQLITE_NULL && NativeSqlite.ColumnBytes(metaStmt, 3) > 0)
                    continue;

                if (payloadStmt == 0)
                {
                    var payPrepRc = NativeSqlite.PrepareV2(
                        db,
                        "SELECT step_payload FROM steps WHERE idx = ?1 LIMIT 1",
                        -1,
                        out payloadStmt,
                        out _);

                    if (payPrepRc == NativeSqlite.SQLITE_BUSY || payPrepRc == NativeSqlite.SQLITE_LOCKED)
                    {
                        transientError = true;
                        return null;
                    }

                    if (payPrepRc != NativeSqlite.SQLITE_OK || payloadStmt == 0)
                        return null;
                }
                else
                {
                    _ = NativeSqlite.Reset(payloadStmt);
                }

                if (NativeSqlite.BindInt(payloadStmt, 1, stepIdx) != NativeSqlite.SQLITE_OK)
                    continue;

                var payRc = NativeSqlite.Step(payloadStmt);
                if (payRc == NativeSqlite.SQLITE_BUSY || payRc == NativeSqlite.SQLITE_LOCKED)
                {
                    transientError = true;
                    return null;
                }

                if (payRc != NativeSqlite.SQLITE_ROW)
                    continue;

                var payPtr = NativeSqlite.ColumnBlob(payloadStmt, 0);
                var payLen = NativeSqlite.ColumnBytes(payloadStmt, 0);
                if (payPtr == 0 || payLen <= 0)
                    continue;

                var paySpan = new ReadOnlySpan<byte>((void*)payPtr, payLen);
                if (!TryExtractUpdateStepsJson(paySpan, out var jsonBytes))
                    continue;

                var parseStatus = TryParseChecklistStepsJson(jsonBytes, stepIdx, out var parsed);
                if (parseStatus == ChecklistJsonParseStatus.ExplicitEmpty)
                {
                    // Latest applied checklist is explicitly empty: clear checklist, do not resurrect an older 100% list.
                    return null;
                }

                if (parseStatus == ChecklistJsonParseStatus.Valid && parsed is not null)
                    return parsed;
            }

            return null;
        }
        finally
        {
            if (payloadStmt != 0) _ = NativeSqlite.Finalize(payloadStmt);
            if (metaStmt != 0) _ = NativeSqlite.Finalize(metaStmt);
        }
    }

    /// <summary>
    /// Checks <c>steps.metadata</c> protobuf path <c>field 4 -> field 2 == "update_steps"</c> without allocations.
    /// </summary>
    internal static bool IsUpdateStepsToolMetadata(ReadOnlySpan<byte> metadata)
    {
        var offset = 0;
        while (offset < metadata.Length)
        {
            if (!TryReadVarint(metadata, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 4 && wireType == 2)
            {
                if (!TryReadBytes(metadata, ref offset, out var toolInfo)) return false;
                if (ToolInfoHasName(toolInfo, "update_steps"u8))
                    return true;
            }
            else
            {
                if (!SkipField(metadata, ref offset, wireType)) return false;
            }
        }

        return false;
    }

    private static bool ToolInfoHasName(ReadOnlySpan<byte> toolInfo, ReadOnlySpan<byte> expectedName)
    {
        var offset = 0;
        while (offset < toolInfo.Length)
        {
            if (!TryReadVarint(toolInfo, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 2 && wireType == 2)
            {
                if (!TryReadBytes(toolInfo, ref offset, out var nameBytes)) return false;
                if (nameBytes.SequenceEqual(expectedName))
                    return true;
            }
            else
            {
                if (!SkipField(toolInfo, ref offset, wireType)) return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Extracts the <c>steps</c> JSON UTF-8 slice from <c>step_payload.field 140 -> repeated field 1 (KeyValue)</c>.
    /// </summary>
    internal static bool TryExtractUpdateStepsJson(ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> stepsJsonUtf8)
    {
        stepsJsonUtf8 = default;
        var offset = 0;

        while (offset < payload.Length)
        {
            if (!TryReadVarint(payload, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 140 && wireType == 2)
            {
                if (!TryReadLengthRange(payload, ref offset, out var start, out var len)) return false;
                if (TryFindKeyValueInArgs(payload.Slice(start, len), "steps"u8, out var relStart, out var relLen))
                {
                    stepsJsonUtf8 = payload.Slice(start + relStart, relLen);
                    return true;
                }
            }
            else
            {
                if (!SkipField(payload, ref offset, wireType)) return false;
            }
        }

        return false;
    }

    private static bool TryFindKeyValueInArgs(
        ReadOnlySpan<byte> argsSection,
        ReadOnlySpan<byte> targetKey,
        out int valueStart,
        out int valueLen)
    {
        valueStart = 0;
        valueLen = 0;
        var offset = 0;

        while (offset < argsSection.Length)
        {
            if (!TryReadVarint(argsSection, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 1 && wireType == 2)
            {
                if (!TryReadLengthRange(argsSection, ref offset, out var kvStart, out var kvLen)) return false;
                if (TryDecodeKeyValuePair(argsSection.Slice(kvStart, kvLen), targetKey, out var relStart, out var relLen))
                {
                    valueStart = kvStart + relStart;
                    valueLen = relLen;
                    return true;
                }
            }
            else
            {
                if (!SkipField(argsSection, ref offset, wireType)) return false;
            }
        }

        return false;
    }

    private static bool TryDecodeKeyValuePair(
        ReadOnlySpan<byte> kvBytes,
        ReadOnlySpan<byte> targetKey,
        out int valueStart,
        out int valueLen)
    {
        valueStart = 0;
        valueLen = 0;
        var offset = 0;
        var keyMatched = false;
        var foundStart = 0;
        var foundLen = 0;
        var hasVal = false;

        while (offset < kvBytes.Length)
        {
            if (!TryReadVarint(kvBytes, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 1 && wireType == 2)
            {
                if (!TryReadBytes(kvBytes, ref offset, out var kBytes)) return false;
                keyMatched = kBytes.SequenceEqual(targetKey);
            }
            else if (fieldNumber == 2 && wireType == 2)
            {
                if (!TryReadLengthRange(kvBytes, ref offset, out var vStart, out var vLen)) return false;
                foundStart = vStart;
                foundLen = vLen;
                hasVal = true;
            }
            else
            {
                if (!SkipField(kvBytes, ref offset, wireType)) return false;
            }
        }

        if (keyMatched && hasVal && foundLen > 0)
        {
            valueStart = foundStart;
            valueLen = foundLen;
            return true;
        }

        return false;
    }

    private static bool TryReadLengthRange(ReadOnlySpan<byte> data, ref int offset, out int start, out int length)
    {
        start = 0;
        length = 0;
        if (!TryReadVarint(data, ref offset, out var lenU64)) return false;
        if (lenU64 > (ulong)(data.Length - offset)) return false;
        start = offset;
        length = (int)lenU64;
        offset += length;
        return true;
    }

    /// <summary>
    /// Streams a <c>steps</c> JSON array via <see cref="Utf8JsonReader"/>, counting only allowlisted
    /// <c>status</c> enums and skipping <c>title</c> without ever allocating strings for task text.
    /// </summary>
    internal static ChecklistJsonParseStatus TryParseChecklistStepsJson(
        ReadOnlySpan<byte> jsonUtf8,
        int sourceStepIdx,
        out AgyTaskChecklistProgress? progress)
    {
        progress = null;
        if (jsonUtf8.IsEmpty)
            return ChecklistJsonParseStatus.InvalidOrUnsupported;

        try
        {
            var reader = new Utf8JsonReader(jsonUtf8, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                return ChecklistJsonParseStatus.InvalidOrUnsupported;

            var done = 0;
            var inProgress = 0;
            var pending = 0;
            var skipped = 0;
            var failed = 0;
            var total = 0;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                    break;

                if (reader.TokenType != JsonTokenType.StartObject)
                    return ChecklistJsonParseStatus.InvalidOrUnsupported;

                if (++total > MaxChecklistItems)
                    return ChecklistJsonParseStatus.InvalidOrUnsupported;

                var itemKind = 0; // 1=done, 2=in_progress, 3=pending, 4=skipped, 5=failed
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        return ChecklistJsonParseStatus.InvalidOrUnsupported;

                    var isStatusProp = reader.ValueTextEquals("status"u8);
                    if (!reader.Read())
                        return ChecklistJsonParseStatus.InvalidOrUnsupported;

                    if (!isStatusProp)
                    {
                        // Privacy invariant: skip "title" and all other fields without allocating strings.
                        reader.Skip();
                        continue;
                    }

                    if (reader.TokenType != JsonTokenType.String)
                        return ChecklistJsonParseStatus.InvalidOrUnsupported;

                    if (reader.ValueTextEquals("done"u8)) itemKind = 1;
                    else if (reader.ValueTextEquals("in_progress"u8)) itemKind = 2;
                    else if (reader.ValueTextEquals("pending"u8)) itemKind = 3;
                    else if (reader.ValueTextEquals("skipped"u8)) itemKind = 4;
                    else if (reader.ValueTextEquals("failed"u8)) itemKind = 5;
                    else return ChecklistJsonParseStatus.InvalidOrUnsupported;
                }

                switch (itemKind)
                {
                    case 1: done++; break;
                    case 2: inProgress++; break;
                    case 3: pending++; break;
                    case 4: skipped++; break;
                    case 5: failed++; break;
                    default: return ChecklistJsonParseStatus.InvalidOrUnsupported;
                }
            }

            // Force validation through EOF before committing progress or clearing a checklist.
            // Whitespace and comments follow the same reader policy as the array itself.
            if (reader.TokenType != JsonTokenType.EndArray || reader.Read())
                return ChecklistJsonParseStatus.InvalidOrUnsupported;

            if (total == 0)
                return ChecklistJsonParseStatus.ExplicitEmpty;

            progress = new AgyTaskChecklistProgress(
                Done: done,
                InProgress: inProgress,
                Pending: pending,
                Skipped: skipped,
                Failed: failed,
                Total: total,
                SourceStepIdx: sourceStepIdx);
            return ChecklistJsonParseStatus.Valid;
        }
        catch (JsonException)
        {
            return ChecklistJsonParseStatus.InvalidOrUnsupported;
        }
    }
}
