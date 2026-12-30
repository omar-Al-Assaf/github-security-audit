using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record FindingSummary(Guid Id, long RepositoryId, string CheckId, string Branch, string Subject,
    string Status, long Version, Guid? Assignee);
public sealed record FindingOccurrence(Guid AssessmentId, Guid JobId, Guid EvidenceId, DateTime ObservedAt);
public sealed record FindingEvent(string Kind, string? Status, Guid? Actor, Guid? Assignee, string? Reason, DateTime At,
    Guid? ReverificationJobId);
public sealed record ReverificationComparison(Guid FindingId, string Outcome, string Reason, bool Applied, Guid? EvidenceId);
public sealed record ReverificationBasis(Guid BaselineJobId, Guid OriginalPolicyVersionId, Guid CurrentPolicyVersionId,
    Guid? RepairPlanId, JsonElement? OriginalObservation);
public sealed record FindingDetails(FindingSummary Finding, Guid LatestJobId, string LatestVerdict, DateTime LastObservedAt,
    IReadOnlyList<FindingOccurrence> Occurrences, IReadOnlyList<FindingEvent> Events);

public sealed class FindingStore(NpgsqlDataSource tenant)
{
    public async Task<ReverificationBasis?> ReadBasisAsync(Guid jobId, CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT a.job_id, a.policy_version_id, j.policy_version_id, rv.repair_plan_id,
                CASE WHEN previous.check_result_id IS NOT NULL THEN jsonb_build_object('check', previous.check_code,
                    'required', previous.expected, 'observed', previous.observed) END
            FROM reverification rv JOIN assessment a ON a.assessment_id = rv.baseline_assessment_id
            JOIN work_job j ON j.job_id = rv.job_id
            LEFT JOIN check_result current ON current.assessment_id = rv.new_assessment_id
            LEFT JOIN check_result previous ON previous.assessment_id = a.assessment_id AND previous.check_code = current.check_code
                AND previous.effective_question = current.effective_question AND previous.target_key = current.target_key
            WHERE rv.job_id = @job
            """);
        query.Parameters.AddWithValue("job", jobId);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(row.GetGuid(0), row.GetGuid(1), row.GetGuid(2),
            row.IsDBNull(3) ? null : row.GetGuid(3),
            row.IsDBNull(4) ? null : row.GetFieldValue<JsonElement>(4)) : null;
    }

    public Task<IReadOnlyList<FindingSummary>> ReadListAsync(Guid? jobId, CancellationToken token) =>
        ReadForJobsAsync(jobId is { } id ? [id] : null, token);

    public async Task<IReadOnlyList<FindingSummary>> ReadForJobsAsync(Guid[]? jobIds, CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT f.finding_id, f.github_repository_id, f.check_code, f.scope_key, f.subject_key,
                f.status, f.follow_up_version, f.assigned_account_id FROM finding f
            WHERE @jobs IS NULL OR EXISTS (SELECT 1 FROM finding_occurrence o JOIN assessment a USING (assessment_id)
                WHERE o.finding_id = f.finding_id AND a.job_id = ANY(@jobs))
            ORDER BY f.last_applied_observed_at DESC, f.finding_id
            """);
        query.Parameters.AddWithValue("jobs", NpgsqlDbType.Array | NpgsqlDbType.Uuid, (object?)jobIds ?? DBNull.Value);
        var findings = new List<FindingSummary>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            findings.Add(ReadSummary(rows));
        return findings;
    }

    public async Task<FindingDetails?> ReadAsync(Guid id, CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT f.finding_id, f.github_repository_id, f.check_code, f.scope_key, f.subject_key,
                f.status, f.follow_up_version, f.assigned_account_id, a.job_id, r.verdict, f.last_applied_observed_at
            FROM finding f JOIN check_result r ON r.check_result_id = f.last_applied_result_id
            JOIN assessment a USING (assessment_id) WHERE f.finding_id = @id;
            SELECT o.assessment_id, a.job_id, o.primary_evidence_id, a.collection_finished_at
            FROM finding_occurrence o JOIN assessment a USING (assessment_id)
            WHERE o.finding_id = @id ORDER BY a.collection_finished_at DESC, o.assessment_id;
            SELECT event_kind, status, actor_account_id, assigned_account_id, reason, occurred_at, reverification_job_id
            FROM finding_event WHERE finding_id = @id ORDER BY occurred_at DESC, event_id
            """);
        query.Parameters.AddWithValue("id", id);
        await using var rows = await query.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token))
            return null;
        var summary = ReadSummary(rows);
        var jobId = rows.GetGuid(8);
        var verdict = rows.GetString(9);
        var lastObserved = rows.GetDateTime(10);
        var occurrences = new List<FindingOccurrence>();
        var events = new List<FindingEvent>();
        await rows.NextResultAsync(token);
        while (await rows.ReadAsync(token))
            occurrences.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetGuid(2), rows.GetDateTime(3)));
        await rows.NextResultAsync(token);
        while (await rows.ReadAsync(token))
            events.Add(new(rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1),
                rows.IsDBNull(2) ? null : rows.GetGuid(2), rows.IsDBNull(3) ? null : rows.GetGuid(3),
                rows.IsDBNull(4) ? null : rows.GetString(4), rows.GetDateTime(5), rows.IsDBNull(6) ? null : rows.GetGuid(6)));
        return new(summary, jobId, verdict, lastObserved, occurrences, events);
    }

    public async Task<IReadOnlyList<ReverificationComparison>> ReadComparisonsAsync(Guid jobId, CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT finding_id, outcome, reason, applied, evidence_id FROM reverification_finding
            WHERE job_id = @job AND outcome IS NOT NULL ORDER BY finding_id
            """);
        query.Parameters.AddWithValue("job", jobId);
        var comparisons = new List<ReverificationComparison>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            comparisons.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetBoolean(3),
                rows.IsDBNull(4) ? null : rows.GetGuid(4)));
        return comparisons;
    }

    public async Task<bool> UpdateAsync(Guid id, long version, Guid actorId, string action, string? status,
        Guid? assignee, string? reason, CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT update_finding_follow_up(@id, @version, @actor, @action, @status, @assignee, @reason)
            """);
        query.Parameters.AddWithValue("id", id);
        query.Parameters.AddWithValue("version", version);
        query.Parameters.AddWithValue("actor", actorId);
        query.Parameters.AddWithValue("action", action);
        query.Parameters.AddWithValue("status", NpgsqlDbType.Text, (object?)status ?? DBNull.Value);
        query.Parameters.AddWithValue("assignee", NpgsqlDbType.Uuid, (object?)assignee ?? DBNull.Value);
        query.Parameters.AddWithValue("reason", NpgsqlDbType.Text, (object?)reason ?? DBNull.Value);
        return await query.ExecuteScalarAsync(token) is true;
    }

    private static FindingSummary ReadSummary(NpgsqlDataReader row) =>
        new(row.GetGuid(0), row.GetInt64(1), row.GetString(2), row.GetString(3), row.GetString(4),
            row.GetString(5), row.GetInt64(6), row.IsDBNull(7) ? null : row.GetGuid(7));
}
