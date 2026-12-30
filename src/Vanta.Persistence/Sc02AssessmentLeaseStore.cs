using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record QueuedAssessmentJob(Guid JobId, Guid ConnectionId, Guid RequesterAccountId, Guid MembershipId,
    long AuthorizationVersion, long GitHubOwnerId);

public sealed record AssessmentJobLease(Guid JobId, int AttemptNumber, DateTime StartedAt, DateTime LeaseUntil,
    DateTime DeadlineAt);

public sealed record Sc02LeasedTarget(long RepositoryId, long OwnerId, string Owner, string Repository, Guid PolicyVersionId,
    int? RequiredApprovals, string? PinnedBranch, long InstallationId, string CheckId, JsonElement? ApprovedBypassActors = null,
    bool IsReverification = false, bool IsRepairPlan = false, Guid? RepairPlanId = null, bool InScopeRun = false, JsonElement? CatalogRequirement = null);

public sealed record JobNotification(Guid JobId, string Kind, string Status, string? Reason, DateTime CreatedAt);

public sealed class Sc02AssessmentLeaseStore(NpgsqlDataSource tenantDataSource)
{
    internal (string? Host, int Port, string? Database) DatabaseLocation
    {
        get
        {
            var settings = new NpgsqlConnectionStringBuilder(tenantDataSource.ConnectionString);
            return (settings.Host, settings.Port, settings.Database);
        }
    }

    internal const string JobWithActiveConnection = """
        FROM work_job j
        JOIN github_connection c ON c.connection_id = j.connection_id
        WHERE j.kind IN ('Assessment', 'RepairPlan')
          AND c.status = 'Active'
          AND to_jsonb(c.github_organization_id) = j.input_snapshot -> 'gitHubOrganizationId'
          AND to_jsonb(c.installation_id) = j.input_snapshot -> 'installationId'
          AND c.repository_access @> jsonb_build_array(j.input_snapshot #> '{target,repositoryId}')
        """;

    private const string AvailableJobs = JobWithActiveConnection + "\n" + """
          AND j.status IN ('Queued', 'RetryWaiting') AND j.available_at <= statement_timestamp()
          AND NOT EXISTS (SELECT 1 FROM work_job WHERE status = 'Running')
        """;

    internal const string RunningAttempt = """
        AND j.job_id = @job_id AND j.status = 'Running' AND j.active_attempt_no = @attempt_no
        """;

    public async Task<IReadOnlyList<(long Bucket, DateTime Until)>> ReadLegacyGitHubCooldownsAsync(CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("""
            SELECT CASE WHEN j.reason_code = 'InstallationTokenRateLimited' THEN 0 ELSE c.installation_id END AS bucket,
                max(j.available_at)
            FROM work_job j JOIN github_connection c ON c.connection_id = j.connection_id
            WHERE j.status = 'RetryWaiting' AND j.available_at > statement_timestamp()
              AND (j.reason_code = 'InstallationTokenRateLimited'
                   OR (j.reason_code = 'RateLimited'
                       AND to_jsonb(c.installation_id) = j.input_snapshot -> 'installationId'))
            GROUP BY bucket
            """);
        var deadlines = new List<(long Bucket, DateTime Until)>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            deadlines.Add((rows.GetInt64(0), rows.GetDateTime(1)));
        return deadlines;
    }

    public async Task<QueuedAssessmentJob?> FindNextQueuedAsync(CancellationToken cancellationToken = default,
        long[]? blockedInstallations = null)
    {
        await using var query = tenantDataSource.CreateCommand($"""
            SELECT j.job_id, j.connection_id, j.requester_account_id, j.membership_id, j.authorization_version, c.github_organization_id
            {AvailableJobs}
              AND ((0 <> ALL(@blocked_installations) AND c.installation_id <> ALL(@blocked_installations))
                   OR (j.kind = 'RepairPlan' AND EXISTS (
                       SELECT 1 FROM repair_plan p JOIN repair_objective_version v USING (objective_version_id)
                       WHERE p.job_id = j.job_id AND jsonb_typeof(v.specification -> 'policyPlan') = 'object')))
            ORDER BY j.accepted_at, j.job_id LIMIT 1
            """);
        query.Parameters.AddWithValue("blocked_installations", blockedInstallations ?? []);
        await using var row = await query.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken))
            return null;

        return new QueuedAssessmentJob(row.GetGuid(0), row.GetGuid(1), row.GetGuid(2), row.GetGuid(3), row.GetInt64(4), row.GetInt64(5));
    }

    // The caller chooses the tenant database and checks current central authorization and linkage for this candidate.
    public async Task<AssessmentJobLease?> TryClaimAuthorizedAsync(Guid jobId, TimeSpan leaseDuration, TimeSpan attemptTimeout,
        CancellationToken cancellationToken = default)
    {
        if (jobId == Guid.Empty)
            throw new ArgumentException("The job ID must be valid.", nameof(jobId));
        ArgumentOutOfRangeException.ThrowIfLessThan(leaseDuration, TimeSpan.FromMicroseconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptTimeout, TimeSpan.FromMicroseconds(1));

        await using var connection = await tenantDataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var candidate = new NpgsqlCommand($"""
            SELECT j.attempt_count
            {AvailableJobs}
              AND j.job_id = @job_id
            FOR UPDATE OF j SKIP LOCKED FOR SHARE OF c SKIP LOCKED
            """, connection, transaction);
        candidate.Parameters.AddWithValue("job_id", jobId);
        if (await candidate.ExecuteScalarAsync(cancellationToken) is not int attemptCount)
            return null;

        var attemptNumber = attemptCount + 1;
        await using var save = new NpgsqlCommand("""
            WITH attempt AS (
                INSERT INTO job_attempt (job_id, attempt_no, deadline_at)
                VALUES (@job_id, @attempt_no, statement_timestamp() + @attempt_timeout)
                RETURNING job_id, attempt_no, started_at, deadline_at
            )
            UPDATE work_job j
            SET status = 'Running', attempt_count = attempt.attempt_no, active_attempt_no = attempt.attempt_no,
                available_at = NULL, deadline_at = attempt.deadline_at, reason_code = NULL,
                lease_until = LEAST(attempt.started_at + @lease_duration, attempt.deadline_at)
            FROM attempt WHERE j.job_id = attempt.job_id
            RETURNING attempt.started_at, j.lease_until, j.deadline_at
            """, connection, transaction);
        save.Parameters.AddWithValue("job_id", jobId);
        save.Parameters.AddWithValue("attempt_no", attemptNumber);
        save.Parameters.AddWithValue("attempt_timeout", NpgsqlDbType.Interval, attemptTimeout);
        save.Parameters.AddWithValue("lease_duration", NpgsqlDbType.Interval, leaseDuration);

        AssessmentJobLease lease;
        try
        {
            await using var row = await save.ExecuteReaderAsync(cancellationToken);
            if (!await row.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The locked job could not be claimed.");
            lease = new AssessmentJobLease(jobId, attemptNumber, row.GetDateTime(0), row.GetDateTime(1), row.GetDateTime(2));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation
            && ex.ConstraintName == "work_job_one_running")
        {
            // Another job in this tenant acquired the only running slot. Disposal rolls back this attempt.
            return null;
        }

        await transaction.CommitAsync(cancellationToken);
        return lease;
    }

    public async Task<Sc02LeasedTarget?> ReadLeasedTargetAsync(AssessmentJobLease lease, CancellationToken cancellationToken = default)
    {
        await using var query = tenantDataSource.CreateCommand($$"""
            SELECT (j.input_snapshot #>> '{target,repositoryId}')::bigint, c.github_organization_id,
                j.input_snapshot #>> '{target,owner}', j.input_snapshot #>> '{target,repository}', j.policy_version_id,
                (j.input_snapshot ->> 'requiredApprovals')::integer,
                j.resolved_branches ->> (j.input_snapshot #>> '{target,repositoryId}'), c.installation_id,
                j.input_snapshot #>> '{target,checkId}', j.input_snapshot -> 'approvedBypassActors',
                j.input_snapshot ? 'reverificationBaselineId', j.kind = 'RepairPlan',
                (j.input_snapshot ->> 'repairPlanId')::uuid, j.input_snapshot ? 'scopeRunId', j.input_snapshot -> 'catalogRequirement'
            {{JobWithActiveConnection}}
            {{RunningAttempt}}
              AND j.lease_until > statement_timestamp() AND j.deadline_at > statement_timestamp()
            """);
        AddAttemptParameters(query, lease);

        await using var row = await query.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken))
            return null;

        return new Sc02LeasedTarget(row.GetInt64(0), row.GetInt64(1), row.GetString(2), row.GetString(3), row.GetGuid(4),
            row.IsDBNull(5) ? null : row.GetInt32(5), row.IsDBNull(6) ? null : row.GetString(6), row.GetInt64(7), row.GetString(8),
            row.IsDBNull(9) ? null : row.GetFieldValue<JsonElement>(9), row.GetBoolean(10), row.GetBoolean(11),
            row.IsDBNull(12) ? null : row.GetGuid(12), row.GetBoolean(13), row.IsDBNull(14) ? null : row.GetFieldValue<JsonElement>(14));
    }

    public async Task<IReadOnlyList<Sc02Evidence>> ReadScopeWorkflowReadingsAsync(AssessmentJobLease lease, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("SELECT * FROM scope_workflow_readings(@job_id, @attempt_no)");
        AddAttemptParameters(query, lease);
        var observations = new List<Sc02Evidence>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            observations.Add(new(rows.GetString(0), rows.GetString(1), rows.GetFieldValue<JsonElement>(3), null,
                rows.GetDateTime(2), "Succeeded", 200));
        return observations;
    }

    public async Task<string?> ReadScopeRunBranchAsync(AssessmentJobLease lease, long repositoryId, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("""
            SELECT sibling.resolved_branches ->> CAST(@repository AS text)
            FROM work_job j JOIN work_job sibling ON sibling.scope_run_id = j.scope_run_id
            WHERE j.job_id = @job_id AND j.status = 'Running' AND j.active_attempt_no = @attempt_no
              AND j.lease_until > statement_timestamp() AND j.deadline_at > statement_timestamp()
              AND sibling.input_snapshot #> '{target,repositoryId}' = to_jsonb(@repository)
              AND sibling.resolved_branches ->> CAST(@repository AS text) <> 'repository'
            ORDER BY sibling.accepted_at, sibling.job_id LIMIT 1
            """);
        AddAttemptParameters(query, lease);
        query.Parameters.AddWithValue("repository", repositoryId);
        return await query.ExecuteScalarAsync(token) as string;
    }

    // Only the Worker passes a reference that the GitHub reader has verified for this repository.
    public Task<string?> TryPinBranchAsync(AssessmentJobLease lease, long repositoryId, string reference,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(repositoryId);
        if (reference is null || !reference.StartsWith("refs/heads/", StringComparison.Ordinal) || reference.Length <= "refs/heads/".Length)
            throw new ArgumentException("Expected a full branch reference under refs/heads/.", nameof(reference));

        return TryPinAssessmentTargetAsync(lease, repositoryId, reference, false, cancellationToken);
    }

    public Task<string?> TryPinRepositoryAsync(AssessmentJobLease lease, long repositoryId, CancellationToken token) =>
        TryPinAssessmentTargetAsync(lease, repositoryId, CatalogCheckSettings.RepositoryReference, true, token);

    private async Task<string?> TryPinAssessmentTargetAsync(AssessmentJobLease lease, long repositoryId, string reference,
        bool repositoryScope, CancellationToken cancellationToken)
    {
        // Lock the connection before the job, in the same order as disconnect. Check the clock after obtaining both locks.
        await using var query = tenantDataSource.CreateCommand($$"""
            WITH locked_connection AS MATERIALIZED (
                SELECT c.connection_id
                {{JobWithActiveConnection}}
                {{RunningAttempt}}
                  AND j.input_snapshot #> '{target,repositoryId}' = to_jsonb(@repository_id)
                  AND (j.input_snapshot #>> '{target,checkId}' ~ '^SC-(1[1-9]|2[0-3])$') = @repository_scope
                FOR SHARE OF c
            ), locked_job AS MATERIALIZED (
                SELECT j.job_id, j.lease_until, j.deadline_at
                FROM locked_connection c JOIN work_job j ON j.connection_id = c.connection_id
                WHERE j.kind = 'Assessment'
                {{RunningAttempt}}
                FOR UPDATE OF j
            )
            UPDATE work_job j
            SET resolved_branches = COALESCE(j.resolved_branches, jsonb_build_object(CAST(@repository_id AS text), @reference))
            FROM locked_job
            WHERE j.job_id = locked_job.job_id AND locked_job.lease_until > clock_timestamp()
                AND locked_job.deadline_at > clock_timestamp()
            RETURNING j.resolved_branches ->> CAST(@repository_id AS text)
            """);
        AddAttemptParameters(query, lease);
        query.Parameters.AddWithValue("repository_id", repositoryId);
        query.Parameters.AddWithValue("reference", reference);
        query.Parameters.AddWithValue("repository_scope", repositoryScope);
        return await query.ExecuteScalarAsync(cancellationToken) as string;
    }

    internal static void AddAttemptParameters(NpgsqlCommand query, AssessmentJobLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        query.Parameters.AddWithValue("job_id", lease.JobId);
        query.Parameters.AddWithValue("attempt_no", lease.AttemptNumber);
    }

    public Task<bool> RecoverExpiredAsync(CancellationToken token = default) =>
        CloseAttemptAsync(null, "LeaseExpired", DateTime.UnixEpoch, token);

    public Task<bool> RecordFailureAsync(AssessmentJobLease lease, string reason, DateTime? retryAt, CancellationToken token = default) =>
        CloseAttemptAsync(lease, reason, retryAt, token);

    public async Task<(Guid ConnectionId, long OwnerId)?> ReadFailedJobConnectionAsync(Guid job, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("""
            SELECT j.connection_id, c.github_organization_id FROM work_job j JOIN github_connection c USING (connection_id)
            WHERE j.job_id = @job AND j.status = 'Failed' AND c.status = 'Active'
                AND to_jsonb(c.github_organization_id) = j.input_snapshot -> 'gitHubOrganizationId'
            """);
        query.Parameters.AddWithValue("job", job);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetGuid(0), row.GetInt64(1)) : null;
    }

    public async Task<(Guid JobId, string Kind)?> RetryFailedJobAsync(Guid source, AssessmentRequester requester, Guid key,
        CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("SELECT * FROM retry_failed_job(@source, @account, @membership, @version, @key)");
        query.Parameters.AddWithValue("source", source);
        query.Parameters.AddWithValue("account", requester.AccountId);
        query.Parameters.AddWithValue("membership", requester.MembershipId);
        query.Parameters.AddWithValue("version", requester.AuthorizationVersion);
        query.Parameters.AddWithValue("key", key);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetGuid(0), row.GetString(1)) : null;
    }

    public async Task<(Guid JobId, string Kind)?> ReadRetryOriginAsync(Guid job, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("""
            SELECT previous.job_id, previous.kind FROM work_job current_job
            JOIN work_job previous ON previous.job_id = current_job.retry_of_job_id WHERE current_job.job_id = @job
            """);
        query.Parameters.AddWithValue("job", job);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetGuid(0), row.GetString(1)) : null;
    }

    public async Task<int> SettleJobNotificationsAsync(CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("SELECT settle_job_notifications()");
        return (int)(await query.ExecuteScalarAsync(token))!;
    }

    public async Task<IReadOnlyList<JobNotification>> ReadJobNotificationsAsync(Guid account, Guid? before, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("SELECT * FROM read_job_notifications(@account, @before)");
        query.Parameters.AddWithValue("account", account);
        query.Parameters.AddWithValue("before", NpgsqlDbType.Uuid, (object?)before ?? DBNull.Value);
        var notifications = new List<JobNotification>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            notifications.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2),
                rows.IsDBNull(3) ? null : rows.GetString(3), rows.GetDateTime(4)));
        return notifications;
    }

    public async Task<Guid?> ReadJobRequesterAsync(Guid job, CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("""
            SELECT requester_account_id FROM work_job WHERE job_id = @job AND operation = 'run_assessment'
            """);
        query.Parameters.AddWithValue("job", job);
        return await query.ExecuteScalarAsync(token) is Guid account ? account : null;
    }

    public async Task<(string Kind, string Status)?> CancelRequestedJobAsync(Guid job, Guid account, bool admin,
        CancellationToken token)
    {
        await using var query = tenantDataSource.CreateCommand("SELECT * FROM cancel_requested_job(@job, @account, @admin)");
        query.Parameters.AddWithValue("job", job);
        query.Parameters.AddWithValue("account", account);
        query.Parameters.AddWithValue("admin", admin);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetString(0), row.GetString(1)) : null;
    }

    public Task<bool> CancelJobAsync(Guid jobId, string reason, CancellationToken token) =>
        CancelAsync(jobId, null, reason, token);

    public Task<bool> ApplyRevocationAsync(AssessmentRevocation revocation, CancellationToken token) =>
        CancelAsync(null, revocation, "AuthorizationRevoked", token);

    private async Task<bool> CancelAsync(Guid? jobId, AssessmentRevocation? revocation, string reason, CancellationToken token)
    {
        await using var cmd = tenantDataSource.CreateCommand("""
            WITH cancelled AS (
                UPDATE work_job SET status = 'Cancelled', finished_at = clock_timestamp(),
                    available_at = NULL, lease_until = NULL, deadline_at = NULL, active_attempt_no = NULL, reason_code = @reason
                WHERE operation = 'run_assessment' AND status IN ('Queued', 'Running', 'RetryWaiting')
                    AND (job_id = @job OR (membership_id = @membership AND authorization_version < @version))
                RETURNING job_id, attempt_count, finished_at
            ), closed_attempt AS (
                UPDATE job_attempt a SET status = 'Cancelled', ended_at = c.finished_at, reason_code = @reason
                FROM cancelled c WHERE a.job_id = c.job_id AND a.attempt_no = c.attempt_count AND a.status = 'Running'
            )
            SELECT EXISTS (SELECT 1 FROM cancelled)
            """);
        cmd.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, (object?)jobId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("membership", NpgsqlDbType.Uuid, (object?)revocation?.MembershipId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, (object?)revocation?.Version ?? DBNull.Value);
        cmd.Parameters.AddWithValue("reason", reason);
        return await cmd.ExecuteScalarAsync(token) is true;
    }

    public async Task DeferAuthorizationCheckAsync(Guid jobId, CancellationToken token)
    {
        await using var cmd = tenantDataSource.CreateCommand("""
            UPDATE work_job SET available_at = GREATEST(available_at, statement_timestamp() + interval '5 seconds')
            WHERE job_id = @job AND status IN ('Queued', 'RetryWaiting')
            """);
        cmd.Parameters.AddWithValue("job", jobId);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private async Task<bool> CloseAttemptAsync(AssessmentJobLease? lease, string reason, DateTime? retryAt, CancellationToken token)
    {
        await using var cmd = tenantDataSource.CreateCommand("""
            WITH locked AS MATERIALIZED (
                SELECT job_id, attempt_count, lease_until, deadline_at
                FROM work_job WHERE status = 'Running'
                  AND ((@job_id IS NULL AND lease_until <= statement_timestamp())
                    OR (job_id = @job_id AND active_attempt_no = @attempt_no))
                FOR UPDATE SKIP LOCKED
            ), decision AS MATERIALIZED (
                SELECT job_id, attempt_count, clock_timestamp() AS decided_at, lease_until, deadline_at,
                    (@retry_at IS NOT NULL AND attempt_count < 3) AS retry
                FROM locked
            ), closed AS (
                UPDATE work_job j SET status = CASE WHEN d.retry THEN 'RetryWaiting' ELSE 'Failed' END,
                    available_at = CASE WHEN d.retry THEN GREATEST(d.decided_at, @retry_at) END,
                    finished_at = CASE WHEN NOT d.retry THEN d.decided_at END,
                    lease_until = NULL, deadline_at = NULL, active_attempt_no = NULL, reason_code = @reason
                FROM decision d WHERE j.job_id = d.job_id
                   AND ((@job_id IS NULL AND d.lease_until <= d.decided_at)
                     OR (@job_id IS NOT NULL AND d.lease_until > d.decided_at AND d.deadline_at > d.decided_at))
                RETURNING j.job_id, d.attempt_count, d.decided_at
            )
            UPDATE job_attempt a SET status = 'Failed', ended_at = c.decided_at, reason_code = @reason
            FROM closed c WHERE a.job_id = c.job_id AND a.attempt_no = c.attempt_count
            """);
        cmd.Parameters.AddWithValue("job_id", NpgsqlDbType.Uuid, (object?)lease?.JobId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("attempt_no", NpgsqlDbType.Integer, (object?)lease?.AttemptNumber ?? DBNull.Value);
        cmd.Parameters.AddWithValue("retry_at", NpgsqlDbType.TimestampTz, (object?)retryAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("reason", reason);
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }
}
