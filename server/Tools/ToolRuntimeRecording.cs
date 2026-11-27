using System.Globalization;
using System.Text.Json;
using Lernumi.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Lernumi.Api.Tools;

public sealed partial class ToolRuntimeService
{
    internal async Task<object> Close(RuntimeSession runtime)
    {
        Require(runtime.Mode == "OWNER", "AUTHORIZATION_FORBIDDEN", "Replay sessions cannot close recorded work.", 403);
        return await db.Transaction(async () =>
        {
            object? ended = null;
            if (runtime.WorkSessionId is { } workSessionId)
            {
                await LockAttempt(runtime);
                var work = await db.One("select end_at from assignment_work_sessions where id = @workSessionId for update", new { workSessionId })
                    ?? throw HttpApi.Missing();
                ended = work["end_at"] ?? (await db.One("""
                    update assignment_work_sessions set end_at = date_trunc('milliseconds', clock_timestamp()), updated_at = now()
                        where id = @workSessionId returning end_at
                    """, new { workSessionId }))!["end_at"];
            }
            var closed = await db.One("""
                update tool_runtime_sessions set revoked_at = coalesce(revoked_at, date_trunc('seconds', clock_timestamp())),
                    updated_at = case when revoked_at is null then now() else updated_at end
                where id = @id returning revoked_at
                """, new { id = runtime.Id }) ?? throw Unavailable();
            return new { session = new { id = runtime.WorkSessionId ?? runtime.Id, endAt = HttpApi.Iso(ended ?? closed["revoked_at"]) } };
        });
    }

    internal async Task<(object Receipt, bool Created)> Append(RuntimeSession runtime, RuntimeBatch data)
    {
        return await db.Transaction(async () =>
        {
            var attempt = await LockAttempt(runtime);
            var sessionId = runtime.WorkSessionId!.Value;
            var work = await db.One("select end_at from assignment_work_sessions where id = @sessionId for update", new { sessionId })
                ?? throw HttpApi.Missing();
            Require(attempt["submit_at"] is null && work["end_at"] is null, "WORKSPACE_READ_ONLY", "The work session is closed or submitted.", 403);
            var payloadHash = ReplayJson.Hash(new
            {
                sessionId, clientBatchId = data.Id, seqStart = data.SeqStart, seqEnd = data.SeqEnd,
                clientAt = ClientTime(data.ClientAt), events = data.Events
            });
            var duplicate = await db.One("""
                select * from event_batches where assignment_work_session_id = @sessionId and client_batch_id = @id
                """, new { sessionId, id = data.Id });
            if (duplicate is not null)
            {
                Require(duplicate.Str("payload_hash") == payloadHash, "IDEMPOTENCY_CONFLICT", "This batchId was already used for different events.", 409);
                return (Receipt(duplicate, true), false);
            }

            var previous = await db.One("""
                select seq_end, chain_hash from event_batches where assignment_work_session_id = @sessionId order by seq_end desc limit 1
                """, new { sessionId });
            var expectedSeqStart = (long)(previous?.Get<int>("seq_end") ?? -1) + 1;
            if (data.SeqStart != expectedSeqStart)
                throw new ToolApiException("EVENT_SEQUENCE_CONFLICT", "The event sequence does not continue from the server checkpoint.", 409, new { expectedSeqStart });
            var previousChainHash = previous?.Str("chain_hash");
            var chainHash = ReplayJson.Hash(new { previousChainHash, payloadHash });
            var row = await db.One("""
                insert into event_batches (id, assignment_work_session_id, client_batch_id, seq_start, seq_end,
                    client_at, received_at, events, payload_hash, previous_chain_hash, chain_hash)
                values (@id, @sessionId, @batchId, @seqStart, @seqEnd, @clientAt,
                    date_trunc('milliseconds', clock_timestamp()), cast(@events as jsonb), @payloadHash, @previousChainHash, @chainHash)
                returning *
                """, new
            {
                id = Guid.CreateVersion7(), sessionId, batchId = data.Id, seqStart = data.SeqStart, seqEnd = data.SeqEnd,
                clientAt = TruncateMilliseconds(data.ClientAt), events = data.Events.GetRawText(), payloadHash, previousChainHash, chainHash
            });
            return (Receipt(row!, false), true);
        });
    }

    internal async Task<object> Checkpoint(RuntimeSession runtime)
    {
        var row = await db.Context.AssignmentWorkSessions.Where(work => work.Id == runtime.WorkSessionId)
            .Select(work => new
            {
                work.EndAt, Checkpoint = db.Context.EventBatches.Where(batch => batch.AssignmentWorkSessionId == work.Id)
                    .Max(batch => (int?)batch.SeqEnd) ?? -1
            }).SingleOrDefaultAsync() ?? throw HttpApi.Missing();
        return new { checkpoint = row.Checkpoint, nextSeq = (long)row.Checkpoint + 1, closed = row.EndAt is not null };
    }

    internal async Task<object> ReplaySessions(RuntimeSession runtime, Guid? cursor, int limit)
    {
        var workspaceId = runtime.WorkspaceId;
        var toolId = runtime.ToolId;
        var query = db.Context.AssignmentWorkSessions.Where(session => session.AssignmentWorkspaceId == workspaceId && session.ToolId == toolId);
        if (cursor is { } cursorId)
        {
            var startAt = await query.Where(work => work.Id == cursorId).Select(work => (DateTime?)work.StartAt).SingleOrDefaultAsync()
                ?? throw new ToolApiException("NOT_FOUND", "Replay cursor not found.", 404);
            query = query.Where(work => work.StartAt < startAt || (work.StartAt == startAt && work.Id.CompareTo(cursorId) < 0));
        }
        var items = from work in query
                    join version in db.Context.ToolVersions on work.ToolVersionId equals version.Id
                    from last in db.Context.EventBatches.Where(batch => batch.AssignmentWorkSessionId == work.Id)
                        .OrderByDescending(batch => batch.SeqEnd).Take(1).DefaultIfEmpty()
                    orderby work.StartAt descending, work.Id descending
                    select new
                    {
                        work.Id, work.StartAt, work.EndAt, work.ToolVersionId, version.Version,
                        EventBatchCount = db.Context.EventBatches.LongCount(batch => batch.AssignmentWorkSessionId == work.Id),
                        SeqEnd = (int?)last.SeqEnd, ReceivedAt = (DateTime?)last.ReceivedAt
                    };
        var rows = await items.Take(limit + 1).ToListAsync();
        return new
        {
            sessions = rows.Take(limit).Select(row => new
            {
                id = row.Id, startedAt = HttpApi.Iso(row.StartAt), endedAt = HttpApi.Iso(row.EndAt),
                toolVersion = new { id = row.ToolVersionId, version = row.Version },
                eventBatchCount = row.EventBatchCount, checkpoint = row.SeqEnd ?? -1,
                lastReceivedAt = HttpApi.Iso(row.ReceivedAt), currentRuntimeCompatible = row.ToolVersionId == runtime.ToolVersionId
            }),
            nextCursor = rows.Count > limit ? rows[limit - 1].Id : (Guid?)null
        };
    }

    internal async Task<object> ReplayEvents(RuntimeSession runtime, Guid session, int afterSeq, int limit)
    {
        if (!await db.Context.AssignmentWorkSessions.AnyAsync(row =>
            row.Id == session && row.AssignmentWorkspaceId == runtime.WorkspaceId && row.ToolId == runtime.ToolId))
            throw new ToolApiException("NOT_FOUND", "Replay session not found.", 404);
        var rows = await db.Context.EventBatches.Where(batch => batch.AssignmentWorkSessionId == session && batch.SeqStart > afterSeq)
            .OrderBy(batch => batch.SeqStart).Take(limit + 1).ToListAsync();
        return new
        {
            batches = rows.Take(limit).Select(row => new
            {
                id = row.Id, clientBatchId = row.ClientBatchId, seqStart = row.SeqStart, seqEnd = row.SeqEnd,
                clientAt = ClientTime(row.ClientAt), receivedAt = HttpApi.Iso(row.ReceivedAt),
                events = ToolEndpoints.ReadJson(row.Events), payloadHash = row.PayloadHash,
                previousChainHash = row.PreviousChainHash, chainHash = row.ChainHash
            }),
            nextAfterSeq = rows.Count > limit ? rows[limit - 1].SeqEnd : (int?)null
        };
    }

    private async Task<Row> LockAttempt(RuntimeSession runtime) =>
        await db.One("select submit_at from assessment_attempts where id = @id for update", new { id = runtime.Workspace.AttemptId })
            ?? throw HttpApi.Missing();

    private static object Receipt(Row row, bool duplicate) => new
    {
        accepted = true, duplicate, checkpoint = row.Get<int>("seq_end"),
        batch = new
        {
            id = row.Id(), seqStart = row.Get<int>("seq_start"), seqEnd = row.Get<int>("seq_end"), receivedAt = HttpApi.Iso(row["received_at"]),
            payloadHash = row.Str("payload_hash"), previousChainHash = row.Str("previous_chain_hash"), chainHash = row.Str("chain_hash")
        }
    };

    private static DateTime TruncateMilliseconds(DateTime value) => value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMillisecond));
    private static string ClientTime(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

internal sealed record RuntimeBatch(Guid Id, int SeqStart, int SeqEnd, DateTime ClientAt, JsonElement Events);
