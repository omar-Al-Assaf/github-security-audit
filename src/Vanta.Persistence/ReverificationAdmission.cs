using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed partial class Sc02AssessmentJobStore
{
    public async Task<IReadOnlyList<(Guid Id, int Revision)>> ReadReverificationPoliciesAsync(Guid baselineJobId,
        CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT candidate.policy_version_id, candidate.version_number, candidate.requirements, r.check_code
            FROM assessment a
            JOIN check_result r USING (assessment_id)
            CROSS JOIN policy_version candidate
            WHERE a.job_id = @baseline ORDER BY candidate.version_number DESC
            """);
        query.Parameters.AddWithValue("baseline", baselineJobId);
        var policies = new List<(Guid, int)>();
        await using var row = await query.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token))
        {
            if (ReadCheckSettings(row.GetString(2), row.GetString(3)) is not null)
                policies.Add((row.GetGuid(0), row.GetInt32(1)));
        }
        return policies;
    }

    public async Task<(Guid ConnectionId, long OwnerId)?> ReadReverificationConnectionAsync(Guid baselineJobId,
        CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT j.connection_id, c.github_organization_id
            FROM assessment a JOIN work_job j ON j.job_id = a.job_id
            JOIN github_connection c ON c.connection_id = j.connection_id
            WHERE a.job_id = @baseline AND c.status = 'Active'
            """);
        query.Parameters.AddWithValue("baseline", baselineJobId);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetGuid(0), row.GetInt64(1)) : null;
    }

    public async Task<AssessmentAdmission?> FindAuthorizedReverificationReplayAsync(Guid accountId,
        ReverificationRequest request, CancellationToken token)
    {
        await using var connection = await tenant.OpenConnectionAsync(token);
        return await FindExistingAsync(connection, null, accountId, request.RequestKey, Fingerprint(request), token);
    }

    public async Task<AssessmentAdmission> AcceptAuthorizedReverificationAsync(AssessmentRequester requester,
        ReverificationRequest request, Guid connectionId, long ownerId, CancellationToken token)
    {
        var fingerprint = Fingerprint(request);
        await using var connection = await tenant.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        var existing = await FindExistingAsync(connection, transaction, requester.AccountId, request.RequestKey, fingerprint, token);
        if (existing is not null)
            return existing;

        string? alternative = null;
        if (request.PolicyVersionId is { } policy)
        {
            await using var options = new NpgsqlCommand("""
                SELECT selected.requirements, r.check_code
                FROM assessment a JOIN check_result r USING (assessment_id)
                CROSS JOIN policy_version selected
                WHERE a.job_id = @baseline AND selected.policy_version_id = @policy
                FOR SHARE OF selected
                """, connection, transaction);
            options.Parameters.AddWithValue("baseline", request.BaselineJobId);
            options.Parameters.AddWithValue("policy", policy);
            await using var row = await options.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token) || ReadCheckSettings(row.GetString(0), row.GetString(1)) is not { } settings)
                return new AssessmentAdmission.ScopeUnavailable();
            alternative = JsonSerializer.Serialize(settings, JsonSerializerOptions.Web);
        }

        // Enqueue and link the baseline and captured follow-up versions before the Worker can claim the job.
        // Lock the active connection in the same order as disconnect and normal assessment admission.
        var jobId = Guid.NewGuid();
        await using var insert = new NpgsqlCommand("""
            WITH baseline AS MATERIALIZED (
                SELECT a.assessment_id, j.scope_id, j.policy_version_id, j.connection_id, a.effective_scope, j.input_snapshot,
                    c.installation_id
                FROM assessment a JOIN work_job j ON j.job_id = a.job_id
                JOIN github_connection c ON c.connection_id = j.connection_id
                WHERE a.job_id = @baseline AND c.connection_id = @connection_id AND c.github_organization_id = @owner
                    AND c.status = 'Active' AND to_jsonb(c.github_organization_id) = j.input_snapshot -> 'gitHubOrganizationId'
                    AND c.repository_access @> jsonb_build_array(a.effective_scope -> 'repositoryId')
                    AND CASE WHEN j.input_snapshot #>> '{target,checkId}' ~ '^SC-(1[1-9]|2[0-3])$'
                        THEN a.effective_scope ->> 'branch' = 'repository'
                        ELSE a.effective_scope ->> 'branch' LIKE 'refs/heads/_%' END
                FOR UPDATE OF c
            ), targets AS MATERIALIZED (
                SELECT fo.finding_id, f.follow_up_version FROM baseline b
                JOIN finding_occurrence fo ON fo.assessment_id = b.assessment_id
                JOIN finding f ON f.finding_id = fo.finding_id
                WHERE @finding IS NULL OR fo.finding_id = @finding
            ), accepted AS (
                INSERT INTO work_job (job_id, kind, connection_id, scope_id, policy_version_id, requester_account_id,
                    membership_id, operation, authorization_version, request_key, request_fingerprint, input_snapshot, resolved_branches)
                SELECT @job, 'Assessment', b.connection_id, b.scope_id, coalesce(@policy, b.policy_version_id), @account_id,
                    @membership_id, 'run_assessment', @authorization_version, @request_key, @fingerprint,
                    (CASE WHEN @policy IS NULL THEN b.input_snapshot ELSE
                        (b.input_snapshot - ARRAY['requiredApprovals','requirePullRequest','blockForcePush','approvedBypassActors','catalogRequirement'])
                            || @settings END) - 'scopeRunId'
                        || jsonb_build_object('reverificationBaselineId', b.assessment_id, 'installationId', b.installation_id,
                            'policyVersionId', coalesce(@policy, b.policy_version_id), 'repairPlanId', @plan),
                    jsonb_build_object(b.effective_scope ->> 'repositoryId', b.effective_scope ->> 'branch')
                FROM baseline b
                WHERE (@finding IS NULL OR EXISTS (SELECT 1 FROM targets))
                    AND (EXISTS (SELECT 1 FROM targets) OR @plan IS NOT NULL)
                    AND (@plan IS NULL OR EXISTS (SELECT 1 FROM repair_plan p
                        WHERE p.job_id = @plan AND p.baseline_assessment_id = b.assessment_id
                            AND NOT (p.result ? 'policyPlan') AND p.result ->> 'status' IN ('Repaired', 'AlreadySatisfied')))
                ON CONFLICT (requester_account_id, kind, request_key) DO NOTHING RETURNING job_id, status
            ), comparison AS (
                INSERT INTO reverification (job_id, baseline_assessment_id, repair_plan_id)
                SELECT job_id, assessment_id, @plan FROM accepted CROSS JOIN baseline RETURNING job_id
            ), tracked AS (
                INSERT INTO reverification_finding (job_id, finding_id, follow_up_version)
                SELECT job_id, finding_id, follow_up_version FROM comparison CROSS JOIN targets
            )
            SELECT status FROM accepted
            """, connection, transaction);
        insert.Parameters.AddWithValue("baseline", request.BaselineJobId);
        insert.Parameters.AddWithValue("finding", NpgsqlDbType.Uuid, (object?)request.FindingId ?? DBNull.Value);
        insert.Parameters.AddWithValue("policy", NpgsqlDbType.Uuid, (object?)request.PolicyVersionId ?? DBNull.Value);
        insert.Parameters.AddWithValue("plan", NpgsqlDbType.Uuid, (object?)request.RepairPlanId ?? DBNull.Value);
        insert.Parameters.AddWithValue("settings", NpgsqlDbType.Jsonb, (object?)alternative ?? DBNull.Value);
        insert.Parameters.AddWithValue("connection_id", connectionId);
        insert.Parameters.AddWithValue("owner", ownerId);
        insert.Parameters.AddWithValue("job", jobId);
        insert.Parameters.AddWithValue("account_id", requester.AccountId);
        insert.Parameters.AddWithValue("membership_id", requester.MembershipId);
        insert.Parameters.AddWithValue("authorization_version", requester.AuthorizationVersion);
        insert.Parameters.AddWithValue("request_key", request.RequestKey);
        insert.Parameters.AddWithValue("fingerprint", fingerprint);
        if (await insert.ExecuteScalarAsync(token) is not string status)
            return await FindExistingAsync(connection, transaction, requester.AccountId, request.RequestKey, fingerprint, token)
                ?? new AssessmentAdmission.ScopeUnavailable();

        await transaction.CommitAsync(token);
        return new AssessmentAdmission.Accepted(jobId, status, IsReplay: false);
    }

    private static byte[] Fingerprint(ReverificationRequest request)
    {
        var original = $"reverify:{request.BaselineJobId:D}:{request.FindingId:D}";
        var input = request.PolicyVersionId is null && request.RepairPlanId is null
            ? original : $"{original}:{request.PolicyVersionId:D}:{request.RepairPlanId:D}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(input));
    }
}
