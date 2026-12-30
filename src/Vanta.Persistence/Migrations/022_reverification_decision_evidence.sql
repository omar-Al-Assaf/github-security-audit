DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE OR REPLACE FUNCTION %1$I.finding_result_evidence(p_result uuid)
RETURNS TABLE(evidence_id uuid, source_kind text, fields jsonb, coverage_limitation text, collected_at timestamptz)
LANGUAGE sql STABLE SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
    SELECT e.evidence_id, e.source_kind,
        CASE WHEN e.selected_fields ? 'vantaRead' THEN e.selected_fields -> 'values' ELSE e.selected_fields END,
        e.selected_fields #>> '{vantaRead,coverageLimitation}', e.collected_at
    FROM check_result_evidence l JOIN evidence e ON e.evidence_id = l.evidence_id
    WHERE l.check_result_id = p_result
        AND e.selected_fields #>> '{values,superseded}' IS DISTINCT FROM 'true'
$body$;

CREATE OR REPLACE FUNCTION %1$I.reverification_resolution_evidence(p_result uuid, p_check text, p_expected jsonb,
    p_subject text, p_complete boolean) RETURNS uuid
LANGUAGE sql STABLE SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
    SELECT e.evidence_id FROM finding_result_evidence(p_result) e
    WHERE CASE p_check
        WHEN 'SC-01' THEN CASE e.source_kind
            WHEN 'ClassicProtection' THEN e.fields -> 'pullRequestRequired' = 'true'::jsonb
            WHEN 'Rulesets' THEN e.fields #> '{pullRequestRules,0}' IS NOT NULL END
        WHEN 'SC-03' THEN CASE e.source_kind
            WHEN 'ClassicProtection' THEN e.fields -> 'forcePushBlocked' = 'true'::jsonb
            WHEN 'Rulesets' THEN e.fields #> '{nonFastForwardRules,0}' IS NOT NULL END
        WHEN 'SC-02' THEN CASE e.source_kind
            WHEN 'ClassicProtection' THEN e.coverage_limitation IS NULL
                AND jsonb_typeof(e.fields -> 'requiredApprovingReviewCount') = 'number'
                AND e.fields -> 'requiredApprovingReviewCount' >= p_expected
            WHEN 'Rulesets' THEN EXISTS (SELECT 1 FROM jsonb_array_elements(
                CASE WHEN jsonb_typeof(e.fields) = 'array' THEN e.fields ELSE '[]'::jsonb END) rule
                WHERE rule ->> 'type' = 'pull_request' AND rule ->> 'exclusionReason' IS NULL
                    AND jsonb_typeof(rule -> 'requiredApprovingReviewCount') = 'number'
                    AND rule -> 'requiredApprovingReviewCount' >= p_expected) END
        WHEN 'SC-10' THEN CASE e.source_kind
            WHEN 'RulesetBypass' THEN e.fields ->> 'listState' = 'Visible'
                AND finding_ruleset_subject(e.fields, '{}'::jsonb)::jsonb -> 0 = p_subject::jsonb -> 0
                AND finding_ruleset_subject(e.fields, '{}'::jsonb)::jsonb -> 1 = p_subject::jsonb -> 1
                AND e.fields -> 'rulesetId' = p_subject::jsonb -> 2
                AND (EXISTS (SELECT 1 FROM jsonb_array_elements(
                    CASE WHEN jsonb_typeof(e.fields -> 'bypassActors') = 'array'
                        THEN e.fields -> 'bypassActors' ELSE '[]'::jsonb END) actor
                    WHERE finding_ruleset_subject(e.fields, actor) = p_subject AND actor ->> 'outcome' = 'Satisfied')
                OR (e.coverage_limitation IS NULL AND jsonb_typeof(e.fields -> 'bypassActors') = 'array'
                    AND NOT EXISTS (SELECT 1 FROM jsonb_array_elements(e.fields -> 'bypassActors') actor
                        WHERE finding_ruleset_subject(e.fields, actor) = p_subject)))
            WHEN 'Rulesets' THEN p_complete AND NOT EXISTS (
                SELECT 1 FROM finding_result_evidence(p_result) d WHERE d.source_kind = 'RulesetBypass'
                    AND finding_ruleset_subject(d.fields, '{}'::jsonb)::jsonb -> 0 = p_subject::jsonb -> 0
                    AND finding_ruleset_subject(d.fields, '{}'::jsonb)::jsonb -> 1 = p_subject::jsonb -> 1
                    AND d.fields -> 'rulesetId' = p_subject::jsonb -> 2)
            END
        ELSE p_check ~ '^SC-(0[4-9]|1[1-9]|2[0-4])$'
            AND e.source_kind = 'CatalogDecision' AND e.fields ->> 'verdict' = 'Satisfied'
            AND e.fields -> 'expected' = p_expected
        END
    ORDER BY (e.source_kind = 'RulesetBypass') DESC, e.collected_at DESC, e.evidence_id
    LIMIT 1
$body$;
    $definition$, tenant_schema);
END;
$migration$;
