using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record ReportItem(Guid JobId, long RepositoryId, string Check, string? Scope, string? Question,
    string? Evaluator, Guid PolicyVersionId, string Status, string? Verdict, JsonElement? Expected,
    JsonElement? Observed, Guid? EvidenceId, DateTime? CollectedAt, DateTime? CollectionStartedAt,
    string? Reason, string? EvidenceSource, bool Complete = false, JsonElement? PolicyLayers = null);

public readonly record struct AuditPosition(DateTime OccurredAt, int Source, Guid Id);
public sealed record OrganizationAuditEntry(Guid? Actor, string Action, string TargetKind, string TargetKey, AuditPosition Position)
{
    internal static async Task<IReadOnlyList<OrganizationAuditEntry>> ReadPageAsync(NpgsqlCommand query,
        AuditPosition? before, int limit, CancellationToken token)
    {
        query.Parameters.AddWithValue("before_at", NpgsqlDbType.TimestampTz, (object?)before?.OccurredAt ?? DBNull.Value);
        query.Parameters.AddWithValue("before_source", NpgsqlDbType.Integer, (object?)before?.Source ?? DBNull.Value);
        query.Parameters.AddWithValue("before_id", NpgsqlDbType.Uuid, (object?)before?.Id ?? DBNull.Value);
        query.Parameters.AddWithValue("limit", limit);
        var entries = new List<OrganizationAuditEntry>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            entries.Add(new(rows.IsDBNull(0) ? null : rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                new(rows.GetDateTime(4), rows.GetInt32(5), rows.GetGuid(6))));
        return entries;
    }
}

public sealed partial class Sc02AssessmentResultStore
{
    public Task<IReadOnlyList<ReportItem>> ReadReportItemsAsync(Guid reference, CancellationToken token) =>
        ReadReportItemsAsync([reference], token);

    internal async Task<IReadOnlyList<ReportItem>> ReadReportItemsAsync(Guid[] references, CancellationToken token, bool planning = false)
    {
        await using var query = tenantDataSource.CreateCommand("""
            WITH chosen AS (
                SELECT CASE WHEN @planning THEN coalesce(scope_run_id, job_id) ELSE job_id END AS job_id,
                    scope_run_id, connection_id, policy_version_id, input_snapshot #> '{target,repositoryId}' AS repository
                FROM work_job WHERE job_id = ANY(@refs) AND kind = 'Assessment'
            )
            SELECT j.job_id, (j.input_snapshot #>> '{target,repositoryId}')::bigint,
                j.input_snapshot #>> '{target,checkId}', coalesce(a.effective_scope ->> 'branch',
                    j.resolved_branches ->> (j.input_snapshot #>> '{target,repositoryId}')),
                r.effective_question, a.evaluator_version, j.policy_version_id, j.status, r.verdict,
                CASE WHEN r.check_code = 'SC-10' THEN j.input_snapshot -> 'approvedBypassActors' ELSE r.expected END,
                CASE
                    WHEN r.check_code = 'SC-10' AND a.coverage -> 'complete' = 'true'::jsonb THEN (
                        SELECT jsonb_agg(e.fields - 'detailIdentity') FROM finding_result_evidence(r.check_result_id) e
                        WHERE e.source_kind = 'RulesetBypass' AND e.fields ->> 'listState' = 'Visible')
                    WHEN r.check_code IN ('SC-18', 'SC-20', 'SC-23') AND a.coverage -> 'complete' = 'true'::jsonb THEN (
                        SELECT CASE WHEN bool_and(jsonb_typeof(e.fields -> 'items') IS NOT DISTINCT FROM 'array')
                            THEN jsonb_build_object('summary', r.observed, 'items',
                                coalesce(jsonb_agg(DISTINCT (item.value - ARRAY['ageDays', 'evaluatedAt']))
                                    FILTER (WHERE item.value IS NOT NULL), '[]'::jsonb)) END
                        FROM finding_result_evidence(r.check_result_id) e
                        LEFT JOIN LATERAL jsonb_array_elements(CASE WHEN jsonb_typeof(e.fields -> 'items') = 'array'
                            THEN e.fields -> 'items' ELSE '[]'::jsonb END) item(value) ON true
                        WHERE e.source_kind = CASE r.check_code WHEN 'SC-18' THEN 'DeployKeys'
                                WHEN 'SC-20' THEN 'Webhooks' ELSE 'DependabotAlerts' END)
                    ELSE r.observed
                END,
                proof.evidence_id, a.collection_finished_at, a.collection_started_at,
                coalesce(r.explanation, j.reason_code), proof.source_kind, coalesce(a.coverage -> 'complete' = 'true'::jsonb, false),
                CASE WHEN @planning AND r.check_code BETWEEN 'SC-11' AND 'SC-17' THEN (
                    SELECT jsonb_agg(jsonb_build_object('source', e.source_kind, 'fields', e.fields, 'id', e.evidence_id, 'at', e.collected_at))
                    FROM finding_result_evidence(r.check_result_id) e WHERE e.coverage_limitation IS NULL AND e.source_kind IN
                    ('OrganizationWorkflowPermissions','OrganizationActionsPermissions','OrganizationSelectedActions','OrganizationPrivateForkPolicy')
                ) END
            FROM chosen x JOIN work_job j ON j.job_id = x.job_id OR (x.scope_run_id = x.job_id AND j.scope_run_id = x.job_id)
            LEFT JOIN assessment a ON a.job_id = j.job_id
            LEFT JOIN check_result r USING (assessment_id)
            LEFT JOIN LATERAL (
                SELECT e.evidence_id, e.source_kind FROM finding_result_evidence(r.check_result_id) e
                ORDER BY (EXISTS (SELECT 1 FROM finding_occurrence fo WHERE fo.check_result_id = r.check_result_id
                        AND fo.primary_evidence_id = e.evidence_id)) DESC,
                    (e.source_kind IN ('CatalogDecision', 'RulesetBypass')) DESC, e.evidence_id LIMIT 1
            ) proof ON true
            WHERE j.kind = 'Assessment' AND (NOT @planning OR j.connection_id = x.connection_id AND j.policy_version_id = x.policy_version_id
                AND j.input_snapshot #> '{target,repositoryId}' = x.repository)
            ORDER BY (j.input_snapshot #>> '{target,repositoryId}')::bigint, j.input_snapshot #>> '{target,checkId}', j.job_id
            """);
        query.Parameters.AddWithValue("refs", references);
        query.Parameters.AddWithValue("planning", planning);
        var result = new List<ReportItem>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            result.Add(new(rows.GetGuid(0), rows.GetInt64(1), rows.GetString(2),
                rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                rows.IsDBNull(5) ? null : rows.GetString(5), rows.GetGuid(6), rows.GetString(7),
                rows.IsDBNull(8) ? null : rows.GetString(8),
                rows.IsDBNull(9) ? null : rows.GetFieldValue<JsonElement>(9),
                rows.IsDBNull(10) ? null : rows.GetFieldValue<JsonElement>(10),
                rows.IsDBNull(11) ? null : rows.GetGuid(11), rows.IsDBNull(12) ? null : rows.GetDateTime(12),
                rows.IsDBNull(13) ? null : rows.GetDateTime(13), rows.IsDBNull(14) ? null : rows.GetString(14),
                rows.IsDBNull(15) ? null : rows.GetString(15), rows.GetBoolean(16),
                rows.IsDBNull(17) ? null : rows.GetFieldValue<JsonElement>(17)));
        }
        return result;
    }

    public Task<bool> RecordReportViewAsync(Guid assessment, Guid actor, Guid? comparison, Guid? plan, CancellationToken token) =>
        RecordAccessAsync(assessment, actor, comparison, plan, "view_report", token);

    public Task<bool> RecordAssessmentAccessAsync(Guid assessment, Guid actor, Guid? other, CancellationToken token) =>
        RecordAccessAsync(assessment, actor, other, null, other is null ? "view_evidence" : "compare_assessments", token);

    private async Task<bool> RecordAccessAsync(Guid assessment, Guid actor, Guid? other, Guid? plan, string action, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("SELECT record_assessment_access(@job, @actor, @other, @plan, @action)");
        query.Parameters.AddWithValue("job", assessment);
        query.Parameters.AddWithValue("actor", actor);
        query.Parameters.AddWithValue("other", NpgsqlDbType.Uuid, (object?)other ?? DBNull.Value);
        query.Parameters.AddWithValue("plan", NpgsqlDbType.Uuid, (object?)plan ?? DBNull.Value);
        query.Parameters.AddWithValue("action", action);
        return await query.ExecuteScalarAsync(token) is true;
    }

    public async Task<IReadOnlyList<OrganizationAuditEntry>> ReadAssessmentAuditAsync(AuditPosition? before, int limit, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("""
            SELECT actor_account_id, action, target_kind, target_key, occurred_at, source, identity FROM (
                SELECT actor_account_id, action, target_kind, target_key, occurred_at, 1 AS source, audit_event_id AS identity
                FROM tenant_audit_event
                UNION ALL
                SELECT approved_by, 'approve_repair_objectives', 'repair_objective_version',
                    objective_version_id::text, approved_at, 2, objective_version_id
                FROM repair_objective_version
                UNION ALL
                SELECT actor_account_id, event_kind, 'finding', finding_id::text, occurred_at, 3, event_id
                FROM finding_event WHERE actor_account_id IS NOT NULL
            ) events
            WHERE @before_at IS NULL OR (occurred_at, source, identity) < (@before_at, @before_source, @before_id)
            ORDER BY occurred_at DESC, source DESC, identity DESC LIMIT @limit
            """);
        return await OrganizationAuditEntry.ReadPageAsync(query, before, limit, token);
    }
}
