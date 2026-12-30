-- Historical actor objectives still require a branch. Repository-scoped policy objectives
-- are pinned to an immutable assessment and authorized by the same revision mechanism.
ALTER TABLE repair_objective_version DROP CONSTRAINT repair_objective_version_branch_check,
    ADD CHECK (branch LIKE 'refs/heads/_%' OR
        (branch = 'repository' AND jsonb_typeof(specification -> 'policyPlan') IS NOT DISTINCT FROM 'object'));
