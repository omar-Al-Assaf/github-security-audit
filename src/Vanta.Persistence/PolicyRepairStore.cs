using System.Text.Json;

namespace Vanta.Persistence;

public sealed record PolicyVerification(Guid Baseline, Guid Job, string Outcome, Guid? Evidence, string Effect);

public sealed partial class RepairPlanStore
{
    public async Task<ReportItem[]> ReadPolicySourcesAsync(Guid baseline, CancellationToken token)
    {
        var rows = await new Sc02AssessmentResultStore(tenant).ReadReportItemsAsync([baseline], token, planning: true);
        return rows.Select(TrimInventory).ToArray();
    }

    // The full inventory stays in immutable evidence. An objective needs only the diagnosed
    // resources, and sufficient context to detect conflicting or missing observations.
    private static ReportItem TrimInventory(ReportItem r)
    {
        if (r.Check is not ("SC-18" or "SC-20" or "SC-23") || r.Observed is not { ValueKind: JsonValueKind.Object } o
            || !o.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Object
            || !summary.TryGetProperty("violatingIds", out var list) || list.ValueKind != JsonValueKind.Array
            || !o.TryGetProperty("items", out var inventory) || inventory.ValueKind != JsonValueKind.Array) return r;
        var ids = list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Number && i.TryGetInt64(out _))
            .Select(i => i.GetInt64()).ToHashSet();
        string key = r.Check == "SC-23" ? "number" : "id";
        var items = inventory.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty(key, out var id)
            && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var n) && ids.Contains(n));
        return r with { Observed = JsonSerializer.SerializeToElement(new { summary, items }) };
    }

    internal static bool PolicyInputsValid(PolicyRepairScope request, ReportItem[] sources)
    {
        var index = sources.ToDictionary(r => r.JobId);
        return index.ContainsKey(request.Baseline) && request.Choices.Length > 0
            && PolicyRepairPlanner.ValidUses(request.Uses ?? [], index)
            && request.Choices.DistinctBy(c => c.JobId).Count() == request.Choices.Length
            && request.Choices.All(c => index.TryGetValue(c.JobId, out var r) && r.Verdict == "Violated"
                && PolicyRepairPlanner.Strategy(r.Check) is { } strategy && (!c.Alternative || strategy.Alternative is not null));
    }

    // Re-verification is per original question. Never attest that a forecast caused the outcome.
    public async Task<IReadOnlyList<PolicyVerification>> ReadPolicyVerificationAsync(Guid plan, CancellationToken token)
    {
        await using var q = tenant.CreateCommand("""
            SELECT DISTINCT ON (b.job_id) b.job_id, j.job_id,
                CASE WHEN a.assessment_id IS NULL THEN j.status
                     WHEN r.effective_question IS NULL AND r.verdict = 'Inconclusive' THEN 'Inconclusive'
                     WHEN a.policy_version_id <> b.policy_version_id OR a.effective_scope IS DISTINCT FROM b.effective_scope
                        OR a.evaluator_version IS DISTINCT FROM b.evaluator_version
                        OR old.effective_question IS NULL OR old.effective_question IS DISTINCT FROM r.effective_question
                        OR old.expected IS DISTINCT FROM r.expected THEN 'ChangedBasis'
                     WHEN a.collection_started_at <= pjob.finished_at OR coalesce(positive.id, other.evidence_id) IS NULL THEN 'Inconclusive'
                     WHEN r.verdict = 'Satisfied' AND a.coverage -> 'complete' IS DISTINCT FROM 'true'::jsonb THEN 'Inconclusive'
                     ELSE r.verdict END, coalesce(positive.id, other.evidence_id),
                -- A plan frozen before migration 027 still names the generic SC-17 question.
                CASE WHEN old.check_code = 'SC-17' AND goal ->> 'question' = old.question_key
                    AND old.effective_question IS NOT NULL
                    THEN jsonb_set(goal, '{question}', to_jsonb(old.effective_question)) ELSE goal END, pjob.finished_at
            FROM repair_plan p JOIN work_job pjob ON pjob.job_id = p.job_id
            CROSS JOIN LATERAL jsonb_array_elements(p.result -> 'goals') AS goal
            JOIN assessment b ON b.job_id = (goal ->> 'origin')::uuid
            JOIN check_result old ON old.assessment_id = b.assessment_id
            JOIN reverification rv ON rv.baseline_assessment_id = b.assessment_id
            JOIN work_job j ON j.job_id = rv.job_id AND j.accepted_at >= pjob.finished_at
            LEFT JOIN assessment a ON a.job_id = j.job_id
            LEFT JOIN check_result r ON r.assessment_id = a.assessment_id AND r.check_code = old.check_code
            LEFT JOIN LATERAL (
                SELECT (array_agg(resolved.id ORDER BY resolved.id))[1] AS id
                FROM finding_occurrence fo JOIN finding f USING (finding_id)
                CROSS JOIN LATERAL (SELECT reverification_resolution_evidence(r.check_result_id, r.check_code,
                    r.expected, f.subject_key, a.coverage -> 'complete' = 'true'::jsonb)) resolved(id)
                WHERE fo.check_result_id = old.check_result_id AND r.verdict = 'Satisfied'
                HAVING bool_and(resolved.id IS NOT NULL)
            ) positive ON true
            LEFT JOIN LATERAL (
                SELECT e.evidence_id FROM finding_result_evidence(r.check_result_id) e
                WHERE r.verdict <> 'Satisfied' AND (e.source_kind = 'CatalogDecision' OR EXISTS (
                    SELECT 1 FROM finding_occurrence fo WHERE fo.check_result_id = r.check_result_id AND fo.primary_evidence_id = e.evidence_id))
                ORDER BY e.evidence_id LIMIT 1
            ) other ON true
            WHERE p.job_id = @plan AND p.result ->> 'status' = 'Repaired'
            ORDER BY b.job_id, j.accepted_at DESC, j.job_id DESC
            """);
        q.Parameters.AddWithValue("plan", plan);
        var readings = new List<(PolicyVerification Result, PolicyGoal Goal, DateTime Published)>();
        await using (var reader = await q.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                readings.Add((new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? "Inconclusive" : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3), "Unverified"),
                    reader.GetFieldValue<JsonElement>(4).Deserialize<PolicyGoal>(JsonSerializerOptions.Web)!, reader.GetDateTime(5)));
        var ids = readings.Where(x => x.Result.Outcome is "Satisfied" or "Violated").Select(x => x.Result.Job).ToArray();
        if (ids.Length == 0) return readings.Select(x => x.Result).ToArray();
        var fresh = (await new Sc02AssessmentResultStore(tenant).ReadReportItemsAsync(ids, token)).ToDictionary(r => r.JobId);
        return readings.Select(x =>
        {
            if (!fresh.TryGetValue(x.Result.Job, out var row)) return x.Result;
            var effect = PolicyRepairPlanner.VerifyEffect(x.Goal, row, x.Published);
            return x.Result with { Effect = effect, Outcome = effect == "Inconsistent" ? "Inconclusive" : x.Result.Outcome };
        }).ToArray();
    }
}
