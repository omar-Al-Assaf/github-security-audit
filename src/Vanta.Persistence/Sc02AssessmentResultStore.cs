using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record Sc02JobDetails(string Status, JsonElement? Result, string? ReasonCode = null);
public sealed record PublishedAssessmentRow(Guid JobId, DateTime PublishedAt, string Repository, string Branch,
    string Check, string Verdict, bool PolicyVersionChanged, Guid? FindingId, string? Subject, string? FindingStatus,
    string? Change, string? Reason, bool Applied, Guid? EvidenceId, bool Partial);
public sealed record Sc02Evidence(string Source, string Reference, JsonElement Fields, string? Limitation, DateTime CollectedAt,
    string ReadStatus, int? HttpStatus, string? CoverageLimitation = null);
public sealed record Sc02Publication(Guid PolicyVersionId, long RepositoryId, long OwnerId, string Branch, int? Required,
    int? Observed, string Verdict, string Reason, string Explanation, bool Complete,
    DateTime CollectionStartedAt, DateTime CollectionFinishedAt, IReadOnlyList<Sc02Evidence> Evidence,
    bool? RestrictionConfigured = null, string CheckId = "SC-02", JsonElement? CatalogExpected = null, JsonElement? CatalogObserved = null);

public sealed partial class Sc02AssessmentResultStore(NpgsqlDataSource tenantDataSource)
{
    public RepairPlanStore RepairPlans { get; } = new(tenantDataSource);

    public async Task<Sc02Publication?> ReadReverificationCheckpointAsync(AssessmentJobLease lease, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("""
            SELECT r.checkpoint FROM reverification r JOIN work_job j USING (job_id)
            WHERE j.job_id = @job_id AND j.status = 'Running' AND j.active_attempt_no = @attempt_no
                AND j.lease_until > statement_timestamp() AND j.deadline_at > statement_timestamp()
            """);
        Sc02AssessmentLeaseStore.AddAttemptParameters(query, lease);
        return await query.ExecuteScalarAsync(token) is string checkpoint
            ? JsonSerializer.Deserialize<Sc02Publication>(checkpoint, JsonSerializerOptions.Web) : null;
    }

    public async Task<bool> SaveReverificationCheckpointAsync(AssessmentJobLease lease, Sc02Publication publication,
        CancellationToken token)
    {
        await using var save = tenantDataSource.CreateCommand("SELECT save_reverification_checkpoint(@job_id, @attempt_no, @publication)");
        Sc02AssessmentLeaseStore.AddAttemptParameters(save, lease);
        save.Parameters.AddWithValue("publication", NpgsqlDbType.Jsonb,
            JsonSerializer.Serialize(publication, JsonSerializerOptions.Web));
        return await save.ExecuteScalarAsync(token) is true;
    }

    // The Worker rechecks central authorization before calling this tenant-local transaction.
    public async Task<bool> PublishAsync(AssessmentJobLease lease, Sc02Publication publication,
        CancellationToken cancellationToken = default)
    {
        await using var save = tenantDataSource.CreateCommand("""
            SELECT publish_sc02(@job_id, @attempt_no, @owner, @repository, @policy, @required, @branch, @complete,
                @assessment, @result, @started, @finished, @verdict, @reason, @explanation, @observed, @evidence)
            """);
        Sc02AssessmentLeaseStore.AddAttemptParameters(save, lease);
        save.Parameters.AddWithValue("owner", publication.OwnerId);
        save.Parameters.AddWithValue("assessment", Guid.NewGuid());
        save.Parameters.AddWithValue("result", Guid.NewGuid());
        save.Parameters.AddWithValue("policy", publication.PolicyVersionId);
        save.Parameters.AddWithValue("repository", publication.RepositoryId);
        save.Parameters.AddWithValue("branch", publication.Branch);
        save.Parameters.AddWithValue("started", publication.CollectionStartedAt);
        save.Parameters.AddWithValue("finished", publication.CollectionFinishedAt);
        save.Parameters.AddWithValue("complete", publication.Complete);
        save.Parameters.AddWithValue("verdict", publication.Verdict);
        save.Parameters.AddWithValue("reason", publication.Reason);
        save.Parameters.AddWithValue("explanation", publication.Explanation);
        // The installed routine accepts 0/1 for boolean observations and restores their JSON boolean type.
        save.Parameters.AddWithValue("required", NpgsqlDbType.Integer, (object?)publication.Required ?? DBNull.Value);
        int? observed = publication.Required is not null || publication.CheckId == "SC-10" ? publication.Observed
            : publication.RestrictionConfigured is { } configured ? (configured ? 1 : 0) : null;
        save.Parameters.AddWithValue("observed", NpgsqlDbType.Integer, (object?)observed ?? DBNull.Value);
        var readings = publication.Evidence.Select(evidence => new
        {
            evidence.Source, evidence.Reference, evidence.CollectedAt, evidence.Limitation,
            Fields = new
            {
                VantaRead = new { evidence.ReadStatus, evidence.HttpStatus, evidence.CoverageLimitation },
                Values = evidence.Fields
            }
        });
        save.Parameters.AddWithValue("evidence", NpgsqlDbType.Jsonb,
            JsonSerializer.Serialize(new { publication.CheckId, Readings = readings, publication.CatalogExpected, publication.CatalogObserved }, JsonSerializerOptions.Web));

        return await save.ExecuteScalarAsync(cancellationToken) is true;
    }

    // Page assessments first so all subjects of the last assessment stay on the same page.
    public async Task<IReadOnlyList<PublishedAssessmentRow>> ReadPublishedAsync(Guid? beforeJob, int limit,
        CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("""
            WITH page AS (
                SELECT a.* FROM assessment a
                WHERE @before IS NULL OR (a.published_at, a.job_id) <
                    (SELECT published_at, job_id FROM assessment WHERE job_id = @before)
                ORDER BY a.published_at DESC, a.job_id DESC LIMIT @limit
            )
            SELECT a.job_id, a.published_at, coalesce(nullif((j.input_snapshot #>> '{target,owner}') || '/' ||
                (j.input_snapshot #>> '{target,repository}'), '/'), a.effective_scope ->> 'repositoryId'),
                a.effective_scope ->> 'branch', r.check_code, r.verdict,
                coalesce(b.policy_version_id <> a.policy_version_id, false),
                f.finding_id, f.subject_key, f.status, d.change, d.reason, coalesce(d.applied, false), d.evidence_id,
                j.status = 'Partial'
            FROM page a JOIN work_job j USING (job_id) JOIN check_result r USING (assessment_id)
            LEFT JOIN reverification rv ON rv.job_id = a.job_id
            LEFT JOIN assessment b ON b.assessment_id = rv.baseline_assessment_id
            LEFT JOIN LATERAL (
                SELECT coalesce(c.finding_id, o.finding_id) AS finding_id, CASE
                    WHEN c.outcome IS NOT NULL THEN c.outcome WHEN EXISTS (
                    SELECT 1 FROM finding_event e WHERE e.finding_id = o.finding_id
                    AND e.assessment_id = a.assessment_id AND e.event_kind = 'Opened'
                ) THEN 'Opened' ELSE 'ObservedAgain' END AS change,
                    c.reason, c.applied, coalesce(c.evidence_id, o.primary_evidence_id) AS evidence_id
                FROM (SELECT finding_id, primary_evidence_id FROM finding_occurrence
                    WHERE assessment_id = a.assessment_id AND check_result_id = r.check_result_id) o
                FULL JOIN (SELECT finding_id, outcome, reason, applied, evidence_id FROM reverification_finding
                    WHERE job_id = a.job_id AND check_result_id = r.check_result_id) c USING (finding_id)
            ) d ON true
            LEFT JOIN finding f ON f.finding_id = d.finding_id
            ORDER BY a.published_at DESC, a.job_id DESC, r.check_code, f.subject_key
            """);
        query.Parameters.AddWithValue("before", NpgsqlDbType.Uuid, (object?)beforeJob ?? DBNull.Value);
        query.Parameters.AddWithValue("limit", limit);
        var items = new List<PublishedAssessmentRow>();
        await using var row = await query.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token))
            items.Add(new(row.GetGuid(0), row.GetDateTime(1), row.GetString(2), row.GetString(3), row.GetString(4),
                row.GetString(5), row.GetBoolean(6), row.IsDBNull(7) ? null : row.GetGuid(7),
                row.IsDBNull(8) ? null : row.GetString(8), row.IsDBNull(9) ? null : row.GetString(9),
                row.IsDBNull(10) ? null : row.GetString(10), row.IsDBNull(11) ? null : row.GetString(11),
                row.GetBoolean(12), row.IsDBNull(13) ? null : row.GetGuid(13), row.GetBoolean(14)));
        return items;
    }

    // The caller authorizes reading this organization's evidence before opening its data source.
    public async Task<Sc02JobDetails?> ReadAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        await using var query = tenantDataSource.CreateCommand("""
            SELECT j.status, CASE WHEN r.check_result_id IS NOT NULL THEN jsonb_build_object(
                'check', r.check_code, 'verdict', r.verdict, 'reason', r.reason_code, 'explanation', r.explanation,
                'branch', a.effective_scope ->> 'branch', 'repositoryId', a.effective_scope -> 'repositoryId',
                'policyVersionId', a.policy_version_id, 'publishedAt', a.published_at,
                'repositoryName', nullif((j.input_snapshot #>> '{target,owner}') || '/' || (j.input_snapshot #>> '{target,repository}'), '/'),
                'required', r.expected, 'observed', r.observed,
                'evidence', (SELECT jsonb_agg(jsonb_build_object('evidenceId', e.evidence_id,
                    'source', e.source_kind, 'reference', e.source_reference,
                    'collectedAt', e.collected_at,
                    'fields', CASE WHEN e.selected_fields ? 'vantaRead' THEN e.selected_fields -> 'values' ELSE e.selected_fields END,
                    'limitation', e.limitation_reason, 'readStatus', e.selected_fields #> '{vantaRead,readStatus}',
                    'httpStatus', e.selected_fields #> '{vantaRead,httpStatus}',
                    'coverageLimitation', e.selected_fields #> '{vantaRead,coverageLimitation}')
                    ORDER BY e.source_kind, e.collected_at, e.evidence_id) FROM check_result_evidence l JOIN evidence e ON e.evidence_id = l.evidence_id
                    WHERE l.check_result_id = r.check_result_id)) END, j.reason_code
            FROM work_job j LEFT JOIN assessment a ON a.job_id = j.job_id
            LEFT JOIN check_result r ON r.assessment_id = a.assessment_id
            WHERE j.job_id = @job_id
            """);
        query.Parameters.AddWithValue("job_id", jobId);
        await using var row = await query.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken))
            return null;
        if (row.IsDBNull(1))
            return new Sc02JobDetails(row.GetString(0), null, row.IsDBNull(2) ? null : row.GetString(2));

        return new Sc02JobDetails(row.GetString(0), row.GetFieldValue<JsonElement>(1));
    }
}
