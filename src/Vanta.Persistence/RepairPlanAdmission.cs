using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Vanta.Persistence;

public sealed record RepairPlanRequest(Guid RequestKey, Guid BaselineJobId, Guid ObjectivesVersionId);

public sealed partial class Sc02AssessmentJobStore
{
    public async Task<AssessmentAdmission?> FindAuthorizedRepairReplayAsync(Guid account, RepairPlanRequest request,
        CancellationToken token)
    {
        await using var connection = await tenant.OpenConnectionAsync(token);
        return await FindExistingAsync(connection, null, account, request.RequestKey, Fingerprint(request), token, "RepairPlan");
    }

    public async Task<AssessmentAdmission> AcceptAuthorizedRepairAsync(AssessmentRequester requester, RepairPlanRequest request,
        Guid connectionId, long ownerId, CancellationToken token)
    {
        var fingerprint = Fingerprint(request);
        await using var connection = await tenant.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        var replay = await FindExistingAsync(connection, transaction, requester.AccountId, request.RequestKey, fingerprint, token, "RepairPlan");
        if (replay is not null)
            return replay;
        var jobId = Guid.NewGuid();
        await using var cmd = new NpgsqlCommand("""
            WITH eligible AS MATERIALIZED (
                SELECT a.assessment_id, j.scope_id, a.policy_version_id, c.connection_id, a.effective_scope,
                    j.input_snapshot, c.installation_id, p.requirements
                FROM assessment a JOIN work_job j ON j.job_id = a.job_id
                JOIN policy_version p ON p.policy_version_id = a.policy_version_id
                JOIN github_connection c ON c.connection_id = j.connection_id
                JOIN repair_objective_version v ON v.objective_version_id = @objectives
                    AND to_jsonb(v.repository_id) = a.effective_scope -> 'repositoryId'
                    AND v.branch = a.effective_scope ->> 'branch'
                WHERE a.job_id = @baseline AND (v.specification #>> '{policyPlan,baseline}' = @baseline::text
                    OR NOT (v.specification ? 'policyPlan') AND j.input_snapshot #>> '{target,checkId}' = ANY(@supported_checks))
                    AND c.connection_id = @connection AND c.github_organization_id = @owner
                    AND c.status = 'Active' AND to_jsonb(c.github_organization_id) = j.input_snapshot -> 'gitHubOrganizationId'
                    AND c.repository_access @> jsonb_build_array(a.effective_scope -> 'repositoryId')
                FOR UPDATE OF c
            ), accepted AS (
                INSERT INTO work_job (job_id, kind, connection_id, scope_id, policy_version_id, requester_account_id,
                    membership_id, operation, authorization_version, request_key, request_fingerprint, input_snapshot, resolved_branches)
                SELECT @job, 'RepairPlan', b.connection_id, b.scope_id, b.policy_version_id, @account, @membership,
                    'run_assessment', @authorization_version, @key, @fingerprint,
                    (b.input_snapshot - ARRAY['reverificationBaselineId', 'repairPlanId', 'scopeRunId'])
                        || jsonb_build_object('installationId', b.installation_id, 'branchPolicy',
                            jsonb_strip_nulls(jsonb_build_object(
                                'pullRequest', b.requirements #> '{SC-01,requirePullRequest}',
                                'reviews', b.requirements #> '{SC-02,requiredApprovals}',
                                'forceBlock', b.requirements #> '{SC-03,blockForcePush}'))),
                    jsonb_build_object(b.effective_scope ->> 'repositoryId', b.effective_scope ->> 'branch')
                FROM eligible b
                ON CONFLICT (requester_account_id, kind, request_key) DO NOTHING RETURNING job_id, status
            ), plan AS (
                INSERT INTO repair_plan (job_id, baseline_assessment_id, objective_version_id)
                SELECT job_id, assessment_id, @objectives FROM accepted CROSS JOIN eligible
            )
            SELECT status FROM accepted
            """, connection, transaction);
        cmd.Parameters.AddWithValue("supported_checks", RepairBasis.SupportedChecks.ToArray());
        cmd.Parameters.AddWithValue("objectives", request.ObjectivesVersionId);
        cmd.Parameters.AddWithValue("baseline", request.BaselineJobId);
        cmd.Parameters.AddWithValue("connection", connectionId);
        cmd.Parameters.AddWithValue("owner", ownerId);
        cmd.Parameters.AddWithValue("job", jobId);
        cmd.Parameters.AddWithValue("account", requester.AccountId);
        cmd.Parameters.AddWithValue("membership", requester.MembershipId);
        cmd.Parameters.AddWithValue("authorization_version", requester.AuthorizationVersion);
        cmd.Parameters.AddWithValue("key", request.RequestKey);
        cmd.Parameters.AddWithValue("fingerprint", fingerprint);
        if (await cmd.ExecuteScalarAsync(token) is not string status)
            return await FindExistingAsync(connection, transaction, requester.AccountId, request.RequestKey, fingerprint, token, "RepairPlan")
                ?? new AssessmentAdmission.ScopeUnavailable();
        await transaction.CommitAsync(token);
        return new AssessmentAdmission.Accepted(jobId, status, IsReplay: false);
    }

    private static byte[] Fingerprint(RepairPlanRequest request) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"repair:{request.BaselineJobId:D}:{request.ObjectivesVersionId:D}"));
}
