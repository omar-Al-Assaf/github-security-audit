DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE OR REPLACE FUNCTION %1$I.read_repair_basis(p_job uuid)
RETURNS TABLE(check_code text, verdict text, observed jsonb, expected jsonb) LANGUAGE sql STABLE SECURITY DEFINER
SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
    SELECT r.check_code, r.verdict, CASE
        WHEN r.check_code <> 'SC-10' THEN r.observed
        WHEN a.coverage -> 'complete' = 'true'::jsonb THEN (
            SELECT coalesce(jsonb_agg(e.fields), '[]'::jsonb)
            FROM finding_result_evidence(r.check_result_id) e WHERE e.source_kind = 'RulesetBypass')
        END, r.expected
    FROM repair_plan p
    JOIN check_result r ON r.assessment_id = p.baseline_assessment_id
    JOIN assessment a ON a.assessment_id = p.baseline_assessment_id
    JOIN repair_objective_version v ON v.objective_version_id = p.objective_version_id
    JOIN work_job j ON j.job_id = p.job_id
    WHERE p.job_id = p_job AND to_jsonb(v.repository_id) = a.effective_scope -> 'repositoryId'
        AND v.branch = a.effective_scope ->> 'branch'
        AND j.input_snapshot #> '{target,repositoryId}' = a.effective_scope -> 'repositoryId'
        AND j.resolved_branches ->> v.repository_id::text = v.branch
$body$;
    $definition$, tenant_schema);
END;
$migration$;
