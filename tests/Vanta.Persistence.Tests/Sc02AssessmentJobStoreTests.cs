using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Vanta.GitHub;
using Vanta.Persistence;
using Vanta.Worker;

namespace Vanta.Persistence.Tests;

public sealed class Sc02AssessmentJobStoreTests : IAsyncLifetime
{
    private const string ConnectionEnvironmentVariable = "VANTA_POSTGRES_TEST_CONNECTION";
    private readonly string schema = "vanta_admission_" + Guid.NewGuid().ToString("N");
    private readonly Guid connectionId = Guid.NewGuid();
    private readonly Guid scopeId = Guid.NewGuid();
    private readonly Guid policyVersionId = Guid.NewGuid();
    private readonly AssessmentRequester requester = new(Guid.NewGuid(), Guid.NewGuid(), 1);
    private NpgsqlDataSource database = null!;
    private string? managementSchema;

    [PostgresFact]
    public async Task ReturnsTheJobIdAfterSavingThePolicySnapshotAndSelection()
    {
        var request = NewRequest();
        var store = new Sc02AssessmentJobStore(database);

        var accepted = Assert.IsType<AssessmentAdmission.Accepted>(await store.AcceptAuthorizedAsync(requester, request));

        Assert.Equal("Queued", accepted.Status);
        Assert.False(accepted.IsReplay);
        await using var query = database.CreateCommand("""
            SELECT policy_version_id, requester_account_id, status, attempt_count,
                input_snapshot ->> 'requiredApprovals', input_snapshot -> 'target' ->> 'repositoryId', resolved_branches IS NULL
            FROM work_job WHERE job_id = @job_id
            """);
        query.Parameters.AddWithValue("job_id", accepted.JobId);
        await using var row = await query.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(policyVersionId, row.GetGuid(0));
        Assert.Equal(requester.AccountId, row.GetGuid(1));
        Assert.Equal("Queued", row.GetString(2));
        Assert.Equal(0, row.GetInt32(3));
        Assert.Equal("2", row.GetString(4));
        Assert.Equal("9000000123", row.GetString(5));
        Assert.True(row.GetBoolean(6));
    }

    [PostgresFact]
    public async Task ManagedScopePinsTheSameTargetsAndRootRegardlessOfSelectionOrder()
    {
        await using var configure = database.CreateCommand("""
            UPDATE github_connection SET repository_access = '[3,12]';
            UPDATE policy_version SET requirements = '{"SC-01":{"requirePullRequest":true},"SC-02":{"requiredApprovals":2}}';
            UPDATE assessment_scope SET selection = jsonb_build_object('branchMode', 'Default',
                'repositoryIds', to_jsonb(@repositories), 'checkIds', to_jsonb(@checks))
            """);
        foreach (var reverse in new[] { false, true })
        {
            configure.Parameters.Clear();
            configure.Parameters.AddWithValue("repositories", reverse ? new long[] { 12, 3 } : [3, 12]);
            configure.Parameters.AddWithValue("checks", reverse ? new[] { "SC-02", "SC-01" } : ["SC-01", "SC-02"]);
            await configure.ExecuteNonQueryAsync();
            var root = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
            await using var query = database.CreateCommand("""
                SELECT job_id = @root, input_snapshot #>> '{target,checkId}', (input_snapshot #>> '{target,repositoryId}')::bigint,
                    input_snapshot ->> 'requirePullRequest', input_snapshot ->> 'requiredApprovals'
                FROM work_job WHERE scope_run_id = @root ORDER BY 2, 3
                """);
            query.Parameters.AddWithValue("root", root);
            await using var rows = await query.ExecuteReaderAsync();
            foreach (var check in new[] { "SC-01", "SC-02" })
                foreach (var repo in new long[] { 3, 12 })
                {
                    Assert.True(await rows.ReadAsync());
                    Assert.Equal(check == "SC-01" && repo == 3, rows.GetBoolean(0));
                    Assert.Equal((check, repo), (rows.GetString(1), rows.GetInt64(2)));
                    Assert.Equal(check == "SC-01" ? "true" : "2", rows.GetString(check == "SC-01" ? 3 : 4));
                }
            Assert.False(await rows.ReadAsync());
        }
    }

    [PostgresFact]
    public async Task ConcurrentDistinctAdmissionsRespectCapacityAndReplayStillWorks()
    {
        var otherScope = Guid.NewGuid();
        await using var initialize = database.CreateCommand("""
            INSERT INTO tenant_identity (organization_id, pending_job_limit) VALUES (gen_random_uuid(), 1);
            INSERT INTO github_connection (connection_id, github_organization_id, installation_id, status, repository_access)
                VALUES (@connection, 7000000043, 988, 'Active', '[9000000124]');
            INSERT INTO assessment_scope (scope_id, connection_id, policy_version_id, name, selection)
                VALUES (@scope, @connection, @policy, 'Second link',
                    '{"checkId":"SC-02","branchMode":"Default","repositoryId":9000000124,"owner":"second-org","repository":"second-repo"}')
            """);
        initialize.Parameters.AddWithValue("connection", Guid.NewGuid());
        initialize.Parameters.AddWithValue("scope", otherScope);
        initialize.Parameters.AddWithValue("policy", policyVersionId);
        await initialize.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = NewRequest();
        var second = NewRequest() with { ScopeId = otherScope };

        await using var gateConnection = await database.OpenConnectionAsync(timeout.Token);
        await using var gate = await gateConnection.BeginTransactionAsync(timeout.Token);
        await using var lockCapacity = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('vanta:pending:' || current_schema(), 0))", gateConnection, gate);
        await lockCapacity.ExecuteNonQueryAsync(timeout.Token);
        var firstAttempt = TryAcceptAsync(first, schema + "_first");
        var secondAttempt = TryAcceptAsync(second, schema + "_second");
        await WaitForRowLockAsync(schema + "_first", timeout.Token);
        await WaitForRowLockAsync(schema + "_second", timeout.Token);
        await gate.CommitAsync(timeout.Token);

        var outcomes = await Task.WhenAll(firstAttempt, secondAttempt);
        var store = new Sc02AssessmentJobStore(database);
        var accepted = Assert.Single(outcomes.OfType<AssessmentAdmission.Accepted>());
        Assert.Single(outcomes, value => value is null);
        Assert.Equal(1, await CountJobsAsync());
        var replay = Assert.IsType<AssessmentAdmission.Accepted>(
            await store.AcceptAuthorizedAsync(requester, outcomes[0] is null ? second : first));
        Assert.True(replay.IsReplay);
        Assert.Equal(accepted.JobId, replay.JobId);

        async Task<AssessmentAdmission?> TryAcceptAsync(Sc02AssessmentRequest request, string applicationName)
        {
            await using var caller = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { ApplicationName = applicationName }.ConnectionString);
            try { return await new Sc02AssessmentJobStore(caller).AcceptAuthorizedAsync(requester, request, timeout.Token); }
            catch (PostgresException ex) when (ex.ConstraintName == "work_job_pending_capacity"
                && ex.SqlState == PostgresErrorCodes.CheckViolation) { return null; }
        }
    }

    [PostgresFact]
    public async Task InsufficientCapacityRollsBackTheWholeScopeRun()
    {
        await using var configure = database.CreateCommand("""
            INSERT INTO tenant_identity (organization_id, pending_job_limit) VALUES (gen_random_uuid(), 1);
            UPDATE github_connection SET repository_access = '[3,12]';
            UPDATE assessment_scope SET selection = '{"branchMode":"Default","repositoryIds":[3,12],"checkIds":["SC-02"]}'
            """);
        await configure.ExecuteNonQueryAsync();
        var store = new Sc02AssessmentJobStore(database);
        var request = NewRequest();
        var rejection = await Assert.ThrowsAsync<PostgresException>(() => store.AcceptAuthorizedAsync(requester, request));
        Assert.Equal("work_job_pending_capacity", rejection.ConstraintName);
        Assert.Equal(0, await CountJobsAsync());
        await using var expand = database.CreateCommand("UPDATE tenant_identity SET pending_job_limit = 2 WHERE singleton");
        await expand.ExecuteNonQueryAsync();
        Assert.IsType<AssessmentAdmission.Accepted>(await store.AcceptAuthorizedAsync(requester, request));
        Assert.Equal(2, await CountJobsAsync());
    }

    [PostgresFact]
    public async Task ConcurrentRequestsWithTheSameKeyReturnOneJob()
    {
        var store = new Sc02AssessmentJobStore(database);
        var request = NewRequest();

        var accepted = (await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => store.AcceptAuthorizedAsync(requester, request))))
            .Select(result => Assert.IsType<AssessmentAdmission.Accepted>(result)).ToArray();

        Assert.Single(accepted, result => !result.IsReplay);
        Assert.Single(accepted.Select(result => result.JobId).Distinct());
        Assert.Equal(1L, await CountJobsAsync());
    }

    [PostgresFact]
    public async Task AReusedKeyWithDifferentExplicitInputReturnsConflict()
    {
        var store = new Sc02AssessmentJobStore(database);
        var request = NewRequest();
        await store.AcceptAuthorizedAsync(requester, request);

        var result = await store.AcceptAuthorizedAsync(requester, request with { ScopeRevision = 2 });

        Assert.IsType<AssessmentAdmission.RequestConflict>(result);
        Assert.Equal(1L, await CountJobsAsync());
    }

    [PostgresFact]
    public async Task ReplayKeepsTheAcceptedJobAfterTheScopeChangesAndConnectionIsDisabled()
    {
        var store = new Sc02AssessmentJobStore(database);
        var request = NewRequest();
        var original = Assert.IsType<AssessmentAdmission.Accepted>(await store.AcceptAuthorizedAsync(requester, request));
        await using (var update = database.CreateCommand("""
            UPDATE assessment_scope SET revision = 2;
            UPDATE github_connection SET status = 'Disabled';
            """))
            await update.ExecuteNonQueryAsync();

        var replay = await store.AcceptAuthorizedAsync(requester, request);
        var fresh = await store.AcceptAuthorizedAsync(requester, NewRequest() with { ScopeRevision = 2 });

        Assert.Equal(original with { IsReplay = true }, replay);
        Assert.IsType<AssessmentAdmission.ScopeUnavailable>(fresh);
        Assert.Equal(1L, await CountJobsAsync());
    }

    [PostgresFact]
    public async Task DoesNotAcceptAScopeWhenTheRepositoryIsOutsideTheCurrentConnection()
    {
        await using (var update = database.CreateCommand("UPDATE github_connection SET repository_access = '[]'"))
            await update.ExecuteNonQueryAsync();

        var result = await new Sc02AssessmentJobStore(database).AcceptAuthorizedAsync(requester, NewRequest());

        Assert.IsType<AssessmentAdmission.ScopeUnavailable>(result);
        Assert.Equal(0L, await CountJobsAsync());
    }

    [PostgresFact]
    public async Task ClaimsTheOldestEligibleJobAndCommitsItsAttemptAndLease()
    {
        var admission = new Sc02AssessmentJobStore(database);
        var leases = new Sc02AssessmentLeaseStore(database);
        var delayed = await AcceptJobAsync(admission, NewRequest());
        var request = NewRequest();
        var expected = await AcceptJobAsync(admission, request);
        var newest = await AcceptJobAsync(admission, NewRequest());
        await using (var schedule = database.CreateCommand("""
            UPDATE work_job SET accepted_at = statement_timestamp() - interval '3 minutes',
                available_at = statement_timestamp() + interval '1 day' WHERE job_id = @delayed;
            UPDATE work_job SET accepted_at = statement_timestamp() - interval '2 minutes' WHERE job_id = @expected;
            UPDATE work_job SET accepted_at = statement_timestamp() - interval '1 minute' WHERE job_id = @newest;
            """))
        {
            schedule.Parameters.AddWithValue("delayed", delayed);
            schedule.Parameters.AddWithValue("expected", expected);
            schedule.Parameters.AddWithValue("newest", newest);
            await schedule.ExecuteNonQueryAsync();
        }

        var candidate = Assert.IsType<QueuedAssessmentJob>(await leases.FindNextQueuedAsync());
        Assert.Equal(new QueuedAssessmentJob(expected, connectionId, requester.AccountId, requester.MembershipId,
            requester.AuthorizationVersion, 7000000042), candidate);
        Assert.Null(await leases.TryClaimAuthorizedAsync(delayed, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));

        var claim = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(candidate.JobId,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        Assert.Equal(expected, claim.JobId);
        Assert.Equal(1, claim.AttemptNumber);
        Assert.Equal(TimeSpan.FromMinutes(2), claim.DeadlineAt - claim.StartedAt);
        Assert.Equal(claim.DeadlineAt, claim.LeaseUntil);

        await using var verify = database.CreateCommand("""
            SELECT j.attempt_count, j.lease_until, a.started_at, a.deadline_at, a.status
            FROM work_job j JOIN job_attempt a ON (j.job_id, j.active_attempt_no) = (a.job_id, a.attempt_no)
            WHERE j.job_id = @job AND j.status = 'Running' AND j.deadline_at = a.deadline_at
            """);
        verify.Parameters.AddWithValue("job", expected);
        await using (var row = await verify.ExecuteReaderAsync())
        {
            Assert.True(await row.ReadAsync());
            Assert.Equal(1, row.GetInt32(0));
            Assert.Equal(claim.LeaseUntil, row.GetDateTime(1));
            Assert.Equal(claim.StartedAt, row.GetDateTime(2));
            Assert.Equal(claim.DeadlineAt, row.GetDateTime(3));
            Assert.Equal("Running", row.GetString(4));
        }

        var replay = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(requester, request));
        Assert.Equal(new AssessmentAdmission.Accepted(expected, "Running", IsReplay: true), replay);
    }

    [PostgresFact]
    public async Task SimultaneousClaimsOfDifferentJobsLeaveOnlyOneRunningAttempt()
    {
        var admission = new Sc02AssessmentJobStore(database);
        var leases = new Sc02AssessmentLeaseStore(database);
        var first = await AcceptJobAsync(admission, NewRequest());
        var second = await AcceptJobAsync(admission, NewRequest());
        var duration = TimeSpan.FromMinutes(1);
        var deadline = TimeSpan.FromMinutes(2);

        var claims = await Task.WhenAll(leases.TryClaimAuthorizedAsync(first, duration, deadline),
            leases.TryClaimAuthorizedAsync(second, duration, deadline));

        var winner = Assert.Single(claims.OfType<AssessmentJobLease>());
        Assert.Equal(duration, winner.LeaseUntil - winner.StartedAt);
        Assert.Null(await leases.FindNextQueuedAsync());
        await using var attempts = database.CreateCommand("SELECT job_id FROM job_attempt");
        await using var rows = await attempts.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal(winner.JobId, rows.GetGuid(0));
        Assert.False(await rows.ReadAsync());
    }

    [PostgresFact]
    public async Task RefusesAClaimIfTheConnectionIsDisabledAfterDiscovery()
    {
        var admission = new Sc02AssessmentJobStore(database);
        var leases = new Sc02AssessmentLeaseStore(database);
        var jobId = await AcceptJobAsync(admission, NewRequest());
        Assert.Equal(jobId, (await leases.FindNextQueuedAsync())?.JobId);
        await using (var disable = database.CreateCommand("UPDATE github_connection SET status = 'Disabled'"))
            await disable.ExecuteNonQueryAsync();

        var claim = await leases.TryClaimAuthorizedAsync(jobId, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));

        Assert.Null(claim);
        await using var status = database.CreateCommand("SELECT status FROM work_job");
        Assert.Equal("Queued", await status.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task PreparesTheJobWithItsVerifiedBranchAndKeepsItForTheNextAttempt()
    {
        var leases = new Sc02AssessmentLeaseStore(database);
        var lease = await ClaimJobAsync(leases);
        var github = new BranchGitHub("release/stable");
        using var http = new HttpClient(github);
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(http));

        var prepared = Assert.IsType<Sc02JobPreparation.Ready>(await runner.PrepareLeasedJobAsync(leases, lease, "test-token"));

        Assert.Equal(new Sc02Job(lease.JobId, new GitHubRepositoryTarget("example-org", "example-repo", 9000000123, 7000000042),
            "refs/heads/release/stable", new Sc02PolicySnapshot(policyVersionId, 2)), prepared.Job);
        Assert.Equal(new[] { "/repos/example-org/example-repo", "/repos/example-org/example-repo/branches/release%2Fstable" }, github.Paths);
        Assert.Equal(prepared.Job.ResolvedBranchReference, await ReadPinnedReferenceAsync(lease.JobId));
        Assert.Equal(prepared.Job.ResolvedBranchReference,
            await leases.TryPinBranchAsync(lease, prepared.Job.Repository.RepositoryId, "refs/heads/another-default"));

        await using (var advance = database.CreateCommand("""
            INSERT INTO job_attempt (job_id, attempt_no, deadline_at)
                SELECT job_id, 2, deadline_at FROM work_job WHERE job_id = @job;
            UPDATE work_job SET attempt_count = 2, active_attempt_no = 2 WHERE job_id = @job;
            """))
        {
            advance.Parameters.AddWithValue("job", lease.JobId);
            await advance.ExecuteNonQueryAsync();
        }
        github.DefaultBranch = "new-default";

        Assert.IsType<Sc02JobPreparation.LeaseUnavailable>(await runner.PrepareLeasedJobAsync(leases, lease, "test-token"));
        Assert.Null(await leases.TryPinBranchAsync(lease, prepared.Job.Repository.RepositoryId, "refs/heads/stale"));
        Assert.Equal(prepared, await runner.PrepareLeasedJobAsync(leases, lease with { AttemptNumber = 2 }, "test-token"));
        Assert.Equal(2, github.Paths.Count);
    }

    [PostgresFact]
    public async Task DoesNotPinABranchIfTheLeaseExpiresWhileGitHubIsResponding()
    {
        var leases = new Sc02AssessmentLeaseStore(database);
        var lease = await ClaimJobAsync(leases);
        var github = new BranchGitHub("main", async () =>
        {
            await using var expire = database.CreateCommand("""
                UPDATE work_job SET lease_until = statement_timestamp() - interval '1 second' WHERE job_id = @job;
                """);
            expire.Parameters.AddWithValue("job", lease.JobId);
            await expire.ExecuteNonQueryAsync();
        });
        using var http = new HttpClient(github);

        var result = await new Sc02JobRunner(new GitHubRepositoryReader(http)).PrepareLeasedJobAsync(leases, lease, "test-token");

        Assert.IsType<Sc02JobPreparation.LeaseUnavailable>(result);
        Assert.Equal(2, github.Paths.Count);
        Assert.Null(await ReadPinnedReferenceAsync(lease.JobId));
    }

    [PostgresFact]
    public async Task DoesNotPinTheDefaultBranchReportedInMetadataIfTheBranchCannotBeRead()
    {
        var leases = new Sc02AssessmentLeaseStore(database);
        var lease = await ClaimJobAsync(leases);
        using var http = new HttpClient(new BranchGitHub("main", branchStatus: HttpStatusCode.NotFound));

        var result = await new Sc02JobRunner(new GitHubRepositoryReader(http)).PrepareLeasedJobAsync(leases, lease, "test-token");

        Assert.Equal(new Sc02JobPreparation.TargetUnavailable(policyVersionId,
            new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, HttpStatusCode.NotFound)), result);
        Assert.Null(await ReadPinnedReferenceAsync(lease.JobId));
    }

    [PostgresFact]
    public async Task RunsTheLeasedAssessmentAfterPinningItsBranch()
    {
        var leases = new Sc02AssessmentLeaseStore(database);
        var lease = await ClaimJobAsync(leases);
        var github = new BranchGitHub("main", beforeEvidenceResponse: async () =>
            Assert.Equal("refs/heads/main", await ReadPinnedReferenceAsync(lease.JobId)));
        using var http = new HttpClient(github);
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(http));

        var execution = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "test-token"));

        Assert.Equal(lease.JobId, execution.Result.JobId);
        Assert.Equal(policyVersionId, execution.Result.PolicyVersionId);
        var check = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(execution.Result.Outcome);
        Assert.Equal(ApprovalCheckVerdict.Satisfied, check.Judgment.Verdict);
        Assert.Equal(2, check.Judgment.RequiredApprovals);
        Assert.Equal(2, check.Judgment.HighestProvenApprovals);
        Assert.Equal(7L, Assert.Single(check.Rulesets.Rules).RulesetId);
        Assert.Contains("/repos/example-org/example-repo/rules/branches/main", github.Paths);
        var requestCount = github.Paths.Count;
        Assert.Null(await runner.RunLeasedAsync(leases, lease with { AttemptNumber = 2 }, "test-token"));
        Assert.Equal(requestCount, github.Paths.Count);
    }

    [PostgresFact]
    public async Task PublishesTheJudgmentAndItsEvidenceOnceWithTheCompletedJob()
    {
        var leases = new Sc02AssessmentLeaseStore(database);
        var lease = await ClaimJobAsync(leases);
        var results = new Sc02AssessmentResultStore(database);
        using var http = new HttpClient(new BranchGitHub("main"));
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(http));
        var run = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "test-token"));

        Assert.True(await runner.PublishAsync(results, lease, run));
        Assert.False(await runner.PublishAsync(results, lease, run));

        var saved = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(lease.JobId));
        Assert.Equal("Completed", saved.Status);
        var result = Assert.IsType<System.Text.Json.JsonElement>(saved.Result);
        Assert.Equal("Satisfied", result.GetProperty("verdict").GetString());
        Assert.Equal("refs/heads/main", result.GetProperty("branch").GetString());
        Assert.Equal(2, result.GetProperty("observed").GetInt32());
        Assert.Equal(2, result.GetProperty("evidence").GetArrayLength());
        Assert.Contains(result.GetProperty("evidence").EnumerateArray(), e =>
            e.GetProperty("source").GetString() == "Rulesets"
            && e.GetProperty("fields")[0].GetProperty("rulesetId").GetInt64() == 7);
    }

    [PostgresFact]
    public async Task PublicationWithoutLinkedEvidenceCannotFinishAJob()
    {
        var leases = new Sc02AssessmentLeaseStore(database);
        var lease = await ClaimJobAsync(leases);
        using var http = new HttpClient(new BranchGitHub("main"));
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(http));
        var run = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "test-token"));
        var results = new Sc02AssessmentResultStore(database);
        var observation = new Sc02Publication(policyVersionId, 9000000123, 7000000042, "refs/heads/main",
            2, 2, "Satisfied", "Fixture", "Fixture", true, run.CollectionStartedAt, run.CollectionFinishedAt, []);

        var rejection = await Assert.ThrowsAsync<PostgresException>(
            () => results.PublishAsync(lease, observation));
        Assert.Equal(PostgresErrorCodes.CheckViolation, rejection.SqlState);
        var unchanged = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(lease.JobId));
        Assert.Equal("Running", unchanged.Status);
        Assert.Null(unchanged.Result);
        Assert.True(await runner.PublishAsync(results, lease, run));
    }

    [PostgresFact]
    public async Task DoesNotPublishAnythingIfTheLeaseExpiresAfterCollectingTheEvidence()
    {
        var leases = new Sc02AssessmentLeaseStore(database);
        var lease = await ClaimJobAsync(leases);
        var results = new Sc02AssessmentResultStore(database);
        using var http = new HttpClient(new BranchGitHub("main"));
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(http));
        var run = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "test-token"));
        await using (var expire = database.CreateCommand("UPDATE work_job SET lease_until = statement_timestamp() - interval '1 second'"))
            await expire.ExecuteNonQueryAsync();

        Assert.False(await runner.PublishAsync(results, lease, run));

        var saved = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(lease.JobId));
        Assert.Equal("Running", saved.Status);
        Assert.Null(saved.Result);
        await using var count = database.CreateCommand("SELECT count(*) FROM evidence");
        Assert.Equal(0L, await count.ExecuteScalarAsync());

        Assert.True(await leases.RecoverExpiredAsync());
        var recovered = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(lease.JobId,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
        Assert.Equal(2, recovered.AttemptNumber);
        Assert.Equal("refs/heads/main", await ReadPinnedReferenceAsync(lease.JobId));
        Assert.False(await runner.PublishAsync(results, lease, run));
    }

    [PostgresFact]
    public async Task EvidenceWriteFailureRollsBackTheEntirePublication()
    {
        var leases = new Sc02AssessmentLeaseStore(database);
        var lease = await ClaimJobAsync(leases);
        var results = new Sc02AssessmentResultStore(database);
        using var http = new HttpClient(new BranchGitHub("main"));
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(http));
        var run = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "test-token"));
        await using (var reject = database.CreateCommand("ALTER TABLE evidence ADD CHECK (source_kind <> 'Rulesets')"))
            await reject.ExecuteNonQueryAsync();

        var failure = await Assert.ThrowsAsync<PostgresException>(() => runner.PublishAsync(results, lease, run));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);

        var saved = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(lease.JobId));
        Assert.Equal("Running", saved.Status);
        Assert.Null(saved.Result);
        await using var count = database.CreateCommand("SELECT (SELECT count(*) FROM assessment) + (SELECT count(*) FROM evidence)");
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task RestrictedTenantRolesCanRunAnAssessmentAndOnlyThePublisherCanWriteItsHistory()
    {
        var webRole = schema + "_web";
        var workerRole = schema + "_worker";
        await using var setup = database.CreateCommand($"""
            CREATE ROLE {webRole} NOLOGIN;
            CREATE ROLE {workerRole} NOLOGIN;
            CALL grant_sc02_runtime('{webRole}', '{workerRole}');
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            await using var web = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { Options = $"-c role={webRole}" }.ConnectionString);
            await using var worker = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { Options = $"-c role={workerRole}" }.ConnectionString);
            var jobId = await AcceptJobAsync(new Sc02AssessmentJobStore(web), NewRequest());
            var leases = new Sc02AssessmentLeaseStore(worker);
            var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(jobId,
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));

            using var github = new HttpClient(new BranchGitHub("main"));
            var runner = new Sc02JobRunner(new GitHubRepositoryReader(github));
            var run = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "installation-token"));
            var browserResults = new Sc02AssessmentResultStore(web);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => runner.PublishAsync(browserResults, lease, run));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            Assert.True(await runner.PublishAsync(new Sc02AssessmentResultStore(worker), lease, run));
            Assert.False(await runner.PublishAsync(new Sc02AssessmentResultStore(worker), lease, run));
            foreach (var statement in new[]
            {
                "UPDATE work_job SET finished_at = finished_at + interval '1 second' WHERE job_id = @job",
                "UPDATE job_attempt SET ended_at = ended_at + interval '1 second' WHERE job_id = @job",
                "INSERT INTO job_attempt (job_id, attempt_no, deadline_at) VALUES (@job, 2, clock_timestamp() + interval '1 minute')"
            })
            {
                await using var history = worker.CreateCommand(statement);
                history.Parameters.AddWithValue("job", jobId);
                var immutable = await Assert.ThrowsAsync<PostgresException>(() => history.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.CheckViolation, immutable.SqlState);
            }

            foreach (var role in new[] { web, worker })
            {
                await using var permissions = role.CreateCommand("""
                    SELECT has_table_privilege(table_name, 'INSERT,UPDATE,DELETE,TRUNCATE')
                    FROM unnest(ARRAY['assessment','check_result','evidence','check_result_evidence']) AS tables(table_name)
                    """);
                await using var rows = await permissions.ExecuteReaderAsync();
                for (var i = 0; i < 4; i++)
                {
                    Assert.True(await rows.ReadAsync());
                    Assert.False(rows.GetBoolean(0));
                }
            }
            var published = Assert.IsType<Sc02JobDetails>(await browserResults.ReadAsync(jobId));
            Assert.Equal("Completed", published.Status);
            Assert.Equal(2, published.Result!.Value.GetProperty("evidence").GetArrayLength());
        }
        finally
        {
            await using var cleanup = database.CreateCommand($"""
                DROP OWNED BY {webRole}, {workerRole};
                DROP ROLE {webRole}, {workerRole};
                """);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task InvalidStoredConfigurationIsRejectedWithoutCreatingWork()
    {
        var badConfigurations = new[]
        {
            """UPDATE assessment_scope SET selection = '{"checkId":"SC-02","branchMode":"Default","repositoryId":9000000123,"owner":"..","repository":"example-repo"}'""",
            """UPDATE assessment_scope SET selection = '{"checkId":"SC-02","branchMode":"Default","repositoryId":9000000123,"owner":"example-org","repository":"other/repo"}'""",
            """UPDATE assessment_scope SET selection = '{"checkId":"SC-02","repositoryId":{},"owner":"example-org"}'""",
            """UPDATE policy_version SET requirements = '{"SC-02":{"requiredApprovals":[]}}'""",
            """UPDATE github_connection SET repository_access = '[9000000123,{}]'"""
        };
        foreach (var sql in badConfigurations)
        {
            await using var connection = await database.OpenConnectionAsync();
            // Reset the other inputs so each configuration is independently responsible for rejection.
            await using var update = new NpgsqlCommand("""
                UPDATE assessment_scope SET selection = '{"checkId":"SC-02","branchMode":"Default","repositoryId":9000000123,"owner":"example-org","repository":"example-repo"}';
                UPDATE policy_version SET requirements = '{"SC-02":{"requiredApprovals":2}}';
                UPDATE github_connection SET repository_access = '[9000000123]';
                """ + "\n" + sql, connection);
            await update.ExecuteNonQueryAsync();
            var admission = new Sc02AssessmentJobStore(database);
            Assert.IsType<AssessmentAdmission.ScopeUnavailable>(await admission.AcceptAuthorizedAsync(requester, NewRequest()));
            Assert.Equal(0L, await CountJobsAsync());
        }
    }

    [PostgresFact]
    public async Task WebReadinessUsesTheManagementSchemaWithoutRequiringASession()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var oauth = new LoginGitHub();
        using var backchannel = new HttpClient(oauth);
        await using var app = BuildBrowserApp(organization, null, management, backchannel);
        await app.StartAsync();
        using var browser = MakeBrowser(new Uri(app.Urls.Single()));
        Assert.Equal("Healthy", await browser.GetStringAsync("/health"));
        await SignInAsync(browser, oauth);

        await using var temporarilyUnavailable = management.CreateCommand("ALTER TABLE session RENAME TO offline_session");
        await temporarilyUnavailable.ExecuteNonQueryAsync();
        using var response = await browser.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync());

        await using var restored = management.CreateCommand("ALTER TABLE offline_session RENAME TO session");
        await restored.ExecuteNonQueryAsync();
        Assert.Equal("Healthy", await browser.GetStringAsync("/health"));
    }

    [PostgresFact]
    public async Task BrowserRoutePublishesEvidenceOnceAndRejectsUnauthorizedAccess()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        using var key = RSA.Create(2048);
        var oauth = new LoginGitHub();
        using var backchannel = new HttpClient(oauth);
        await using var app = BuildBrowserApp(organization, scopeId, management, backchannel);
        using var callbackLogs = new OAuthCallbackLogs();
        app.Services.GetRequiredService<ILoggerFactory>().AddProvider(callbackLogs);
        await app.StartAsync();
        var address = new Uri(app.Urls.Single());
        using var browser = MakeBrowser(address);
        await SignInAsync(browser, oauth);
        Assert.False(callbackLogs.HasCallbackParameters);
        var form = await browser.GetStringAsync("/");
        var csrf = FormValue(form, "__RequestVerificationToken");
        var requestKey = FormValue(form, "requestKey");

        using var noCsrf = await PostAssessmentAsync(browser, requestKey, null);
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using var accepted = await PostAssessmentAsync(browser, requestKey, csrf);
        // Simulate losing the reply and reopening the form before attempting the same request.
        var reloaded = await browser.GetStringAsync("/");
        Assert.Equal(requestKey, FormValue(reloaded, "requestKey"));
        using var replay = await PostAssessmentAsync(browser, FormValue(reloaded, "requestKey"),
            FormValue(reloaded, "__RequestVerificationToken"));
        Assert.Equal(HttpStatusCode.Found, accepted.StatusCode);
        Assert.Equal(accepted.Headers.Location, replay.Headers.Location);
        Assert.Equal(1L, await CountJobsAsync());

        using var github = new HttpClient(new BranchGitHub("main"));
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            new Sc02AssessmentResultStore(database), new Sc02JobRunner(new GitHubRepositoryReader(github)),
            new GitHubInstallationTokenIssuer(github, "test-id", key));
        Assert.True(await worker.RunNextAsync());
        var resultUrl = Assert.IsType<Uri>(accepted.Headers.Location).OriginalString;
        var page = await browser.GetStringAsync(resultUrl);
        Assert.Contains("مستوفى", page);
        Assert.Contains("refs/heads/main", page);
        Assert.Contains("Rulesets", page);
        Assert.Contains("ClassicProtection", page);
        Assert.Contains("MinimumMet", page);
        Assert.Contains("The proven review requirement meets the policy minimum.", page);

        oauth.UserId = 102;
        using var outsider = MakeBrowser(address);
        await SignInAsync(outsider, oauth);
        using var denied = await outsider.GetAsync(resultUrl);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        var historyUrl = $"/organizations/{organization}/assessments";
        using var deniedHistory = await outsider.GetAsync(historyUrl);
        Assert.Equal(HttpStatusCode.NotFound, deniedHistory.StatusCode);
        await using (var invite = management.CreateCommand("""
            INSERT INTO membership (membership_id, organization_id, account_id, role, status)
            SELECT gen_random_uuid(), @org, account_id, 'Reviewer', 'Active' FROM account WHERE github_user_id = 102
            """))
        {
            invite.Parameters.AddWithValue("org", organization);
            Assert.Equal(1, await invite.ExecuteNonQueryAsync());
        }
        var home = await outsider.GetStringAsync("/");
        Assert.DoesNotContain("action='/assessments'", home);
        var historyLink = Regex.Match(home, "href='([^']+)'[>]تقييمات المؤسسة</a>").Groups[1].Value;
        Assert.Equal(historyUrl, historyLink);
        var history = await outsider.GetStringAsync(historyLink);
        Assert.Contains("مستوفى", history);
        Assert.Contains($"href='/organizations/{organization}/audit'", history);
        Assert.DoesNotContain($"href='/organizations/{organization}/policies'", history);
        Assert.DoesNotContain($"href='/organizations/{organization}/scopes'", history);
        Assert.DoesNotContain($"href='/organizations/{organization}/members'", history);
        var evidenceLink = Regex.Match(history, "href='([^']+#evidence)'").Groups[1].Value;
        Assert.Equal(resultUrl + "#evidence", evidenceLink);
        var reviewed = await outsider.GetStringAsync(evidenceLink);
        Assert.Contains("id='evidence'", reviewed);
        Assert.Contains("الحد المطلوب 2", reviewed);
        Assert.Contains(policyVersionId.ToString(), reviewed);
        Assert.Contains("ClassicProtection", reviewed);
        Assert.Contains("Rulesets", reviewed);
        Assert.Contains("نجحت القراءة", reviewed);
        using var otherTenant = await outsider.GetAsync($"/organizations/{Guid.NewGuid()}/assessments");
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);

        await using var demote = management.CreateCommand("UPDATE membership SET role = 'Reviewer', authorization_version = 2");
        await demote.ExecuteNonQueryAsync();
        Assert.DoesNotContain("action='/assessments'", await browser.GetStringAsync("/"));
        using var forbidden = await PostAssessmentAsync(browser, Guid.NewGuid().ToString(), csrf);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Contains("مستوفى", await browser.GetStringAsync(resultUrl));
        using var readReplay = await PostAssessmentAsync(browser, requestKey, csrf);
        Assert.Equal(accepted.Headers.Location, readReplay.Headers.Location);

        var failedJob = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
        var leased = Assert.IsType<AssessmentJobLease>(await new Sc02AssessmentLeaseStore(database)
            .TryClaimAuthorizedAsync(failedJob, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)));
        Assert.True(await new Sc02AssessmentLeaseStore(database).RecordFailureAsync(leased, "InstallationTokenInvalidResponse", null));
        var failedPage = await browser.GetStringAsync($"/organizations/{organization}/assessments/{failedJob}");
        Assert.Contains("InstallationTokenInvalidResponse", failedPage);
        Assert.DoesNotContain(failedJob.ToString(), await browser.GetStringAsync(historyUrl));

        await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
        using var fields = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["requestKey"] = requestKey,
            ["__RequestVerificationToken"] = csrf
        });
        using var newDraft = await browser.PostAsync("/assessments/new", fields);
        Assert.Equal(HttpStatusCode.Redirect, newDraft.StatusCode);
        Assert.NotEqual(requestKey, FormValue(await browser.GetStringAsync("/"), "requestKey"));

        await using var unready = management.CreateCommand("UPDATE organization_directory SET status = 'Pending'");
        await unready.ExecuteNonQueryAsync();
        using var unavailable = await browser.GetAsync(resultUrl);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        using var unavailableHistory = await outsider.GetAsync(historyUrl);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailableHistory.StatusCode);
    }

    [PostgresFact]
    public async Task PolicyBrowserReviewsAndApprovesFourChecksAndKeepsTheOriginalVersion()
    {
        const string originalName = "Platform policy & approvals";
        await WithPolicyBrowserAsync(async (browser, _, policies) =>
        {
            Assert.Contains($"href='{policies}'", await browser.GetStringAsync("/"));
            var form = await browser.GetStringAsync(policies + "/new");
            var token = FormValue(form, "__RequestVerificationToken");
            using var preview = await ReviewPolicyAsync(browser, policies, token, originalName, "0");
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            var confirmation = await preview.Content.ReadAsStringAsync();
            Assert.Contains(WebUtility.HtmlEncode(originalName), confirmation);
            await using (var before = database.CreateCommand("SELECT count(*) FROM policy_version"))
                Assert.Equal(1L, await before.ExecuteScalarAsync());

            using var approved = await ApprovePolicyAsync(browser, policies, confirmation);
            Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
            var originalUrl = Assert.IsType<Uri>(approved.Headers.Location).OriginalString;
            var originalVersion = Guid.Parse(originalUrl.Split('/')[^1]);
            Assert.Contains(WebUtility.HtmlEncode(originalName), await browser.GetStringAsync(originalUrl));
            Assert.Contains(originalUrl, await browser.GetStringAsync(policies));
            using var replay = await ApprovePolicyAsync(browser, policies, confirmation);
            Assert.Equal(approved.Headers.Location, replay.Headers.Location);

            var edit = await browser.GetStringAsync(originalUrl + "/edit");
            var editToken = FormValue(edit, "__RequestVerificationToken");
            using var editOne = await ReviewPolicyAsync(browser, originalUrl, editToken, "Revision A", "2");
            using var editTwo = await ReviewPolicyAsync(browser, originalUrl, editToken, "Revision B", "3");
            Assert.Equal(HttpStatusCode.OK, editOne.StatusCode);
            Assert.Equal(HttpStatusCode.OK, editTwo.StatusCode);
            var approvals = await Task.WhenAll(
                ApprovePolicyAsync(browser, originalUrl, await editOne.Content.ReadAsStringAsync()),
                ApprovePolicyAsync(browser, originalUrl, await editTwo.Content.ReadAsStringAsync()));
            using var first = approvals[0];
            using var second = approvals[1];
            var winner = Assert.Single(approvals, response => response.StatusCode == HttpStatusCode.Redirect);
            Assert.Single(approvals, response => response.StatusCode == HttpStatusCode.Conflict);
            var revisedUrl = Assert.IsType<Uri>(winner.Headers.Location).OriginalString;
            Assert.Contains(winner == first ? "Revision A" : "Revision B", await browser.GetStringAsync(revisedUrl));
            await using (var after = database.CreateCommand("SELECT count(*) FROM policy_version"))
                Assert.Equal(3L, await after.ExecuteScalarAsync());
            Assert.Contains(WebUtility.HtmlEncode(originalName), await browser.GetStringAsync(originalUrl));

            await using var saved = database.CreateCommand("""
                SELECT requirements, approved_by, version_number FROM policy_version WHERE policy_version_id = @version
                """);
            saved.Parameters.AddWithValue("version", originalVersion);
            await using var row = await saved.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            using var requirements = JsonDocument.Parse(row.GetString(0));
            Assert.True(requirements.RootElement.GetProperty("SC-01").GetProperty("requirePullRequest").GetBoolean());
            Assert.Equal(0, requirements.RootElement.GetProperty("SC-02").GetProperty("requiredApprovals").GetInt32());
            Assert.True(requirements.RootElement.GetProperty("SC-03").GetProperty("blockForcePush").GetBoolean());
            Assert.Empty(requirements.RootElement.GetProperty("SC-10").GetProperty("approvedBypassActors").EnumerateArray());
            Assert.Equal(requester.AccountId, row.GetGuid(1));
            Assert.Equal(1, row.GetInt32(2));
        });
    }

    [PostgresFact]
    public async Task PolicyBrowserRejectsInvalidOrUnauthorizedApprovalWithoutWritingAVersion()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var token = FormValue(await browser.GetStringAsync("/"), "__RequestVerificationToken");
            using var invalid = await ReviewPolicyAsync(browser, policies, token, "Local policy", "-1");
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var noCsrf = await ReviewPolicyAsync(browser, policies, null, "Local policy", "1");
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
            using var preview = await ReviewPolicyAsync(browser, policies, token, "Local policy", "1");
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            var confirmation = await preview.Content.ReadAsStringAsync();
            using var otherTenant = await ApprovePolicyAsync(browser, $"/organizations/{Guid.NewGuid()}/policies", confirmation);
            Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);

            foreach (var role in new[] { "Evaluator", "Reviewer" })
            {
                await ChangeRoleAsync(management, requester.MembershipId, role);
                using var forbidden = await ApprovePolicyAsync(browser, policies, confirmation);
                Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            }

            await using var count = database.CreateCommand("SELECT count(*) FROM policy_version");
            Assert.Equal(1L, await count.ExecuteScalarAsync());
        });
    }

    [PostgresFact]
    public async Task FailedJobRetryPreservesTheOldAttemptsAndReplaysOneNewRequest()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            var original = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
            var leases = new Sc02AssessmentLeaseStore(database);
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(original,
                    TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
                Assert.Equal(attempt, lease.AttemptNumber);
                Assert.Equal("refs/heads/main", await leases.TryPinBranchAsync(lease, 9000000123L, "refs/heads/main"));
                Assert.True(await leases.RecordFailureAsync(lease, "TransientFailure", DateTime.UnixEpoch));
            }
            var root = $"/organizations/{organization}";
            var form = await browser.GetStringAsync($"{root}/assessments/{original}");
            Assert.Contains("طلب مهمة جديدة بعد معالجة السبب", form);
            var requestKey = FormValue(form, "requestKey");
            var responses = await Task.WhenAll(RetryAsync(), RetryAsync());
            using var first = responses[0];
            using var repeat = responses[1];
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
            Assert.Equal(first.Headers.Location, repeat.Headers.Location);
            var replacement = Guid.Parse(first.Headers.Location!.OriginalString.Split('/')[^1]);
            Assert.NotEqual(original, replacement);
            Assert.Contains(original.ToString(), await browser.GetStringAsync(first.Headers.Location));
            await using var saved = database.CreateCommand("""
                SELECT old.attempt_count, fresh.attempt_count, old.policy_version_id = fresh.policy_version_id,
                    old.resolved_branches = fresh.resolved_branches, old.status, fresh.status
                FROM work_job fresh JOIN work_job old ON old.job_id = fresh.retry_of_job_id
                WHERE fresh.job_id = @new
                """);
            saved.Parameters.AddWithValue("new", replacement);
            await using (var row = await saved.ExecuteReaderAsync())
            {
                Assert.True(await row.ReadAsync());
                Assert.Equal(3, row.GetInt32(0));
                Assert.Equal(0, row.GetInt32(1));
                Assert.True(row.GetBoolean(2));
                Assert.True(row.GetBoolean(3));
                Assert.Equal("Failed", row.GetString(4));
                Assert.Equal("Queued", row.GetString(5));
            }
            await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
            using var denied = await RetryAsync();
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

            Task<HttpResponseMessage> RetryAsync() => ScopeFormAsync(browser, $"{root}/jobs/{original}/retry", form,
                ("requestKey", requestKey));
        });
    }

    [PostgresFact]
    public async Task ManualCancellationAndCompletionInboxUseCurrentAuthorityAndSettleOnce()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            var baseUrl = $"/organizations/{organization}";
            var jobs = new Sc02AssessmentJobStore(database);
            var owned = await AcceptJobAsync(jobs, NewRequest());
            var other = requester with { AccountId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };
            var notOwned = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedAsync(other, NewRequest())).JobId;
            var leases = new Sc02AssessmentLeaseStore(database);
            var active = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(owned,
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
            var page = await browser.GetStringAsync($"{baseUrl}/assessments/{owned}");
            var inbox = $"{baseUrl}/notifications";
            Assert.Contains("إلغاء المهمة", page);
            Assert.DoesNotContain(owned.ToString(), await browser.GetStringAsync(inbox));
            await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
            using var forbiddenReviewer = await CancelAsync(owned);
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenReviewer.StatusCode);

            await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
            using var forbiddenOther = await CancelAsync(notOwned);
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenOther.StatusCode);
            using var cancelled = await CancelAsync(owned);
            Assert.Equal(HttpStatusCode.Redirect, cancelled.StatusCode);
            Assert.Null(await leases.ReadLeasedTargetAsync(active));
            using var replayed = await CancelAsync(owned);
            Assert.Equal(HttpStatusCode.Redirect, replayed.StatusCode);
            await using var stopped = database.CreateCommand("""
                SELECT count(*) FROM job_attempt WHERE job_id = @job AND status = 'Cancelled' AND reason_code = 'CancelledByMember'
                """);
            stopped.Parameters.AddWithValue("job", owned);
            Assert.Equal(1L, await stopped.ExecuteScalarAsync());
            await using var audit = database.CreateCommand("""
                SELECT count(*) FROM tenant_audit_event
                WHERE action = 'cancel_job' AND actor_account_id = @account AND target_key = @job
                """);
            audit.Parameters.AddWithValue("account", requester.AccountId);
            audit.Parameters.AddWithValue("job", owned.ToString());
            Assert.Equal(1L, await audit.ExecuteScalarAsync());

            Assert.Equal(1, (await Task.WhenAll(leases.SettleJobNotificationsAsync(default),
                leases.SettleJobNotificationsAsync(default))).Sum());
            Assert.Equal(0, await new Sc02AssessmentLeaseStore(database).SettleJobNotificationsAsync(default));
            Assert.Equal(owned, Assert.Single(await leases.ReadJobNotificationsAsync(requester.AccountId, null, default)).JobId);
            Assert.Empty(await leases.ReadJobNotificationsAsync(other.AccountId, null, default));
            Assert.Contains(owned.ToString(), await browser.GetStringAsync(inbox));

            await ChangeRoleAsync(management, requester.MembershipId, "Admin");
            using var adminCancel = await CancelAsync(notOwned);
            Assert.Equal(HttpStatusCode.Redirect, adminCancel.StatusCode);
            Assert.Equal(1, await leases.SettleJobNotificationsAsync(default));
            Assert.DoesNotContain(notOwned.ToString(), await browser.GetStringAsync(inbox));
            using var anotherTenant = await browser.GetAsync($"/organizations/{Guid.NewGuid()}/notifications");
            Assert.Equal(HttpStatusCode.NotFound, anotherTenant.StatusCode);
            Assert.Equal(notOwned, Assert.Single(await leases.ReadJobNotificationsAsync(other.AccountId, null, default)).JobId);

            Task<HttpResponseMessage> CancelAsync(Guid job) => ScopeFormAsync(browser, $"{baseUrl}/jobs/{job}/cancel", page,
                ("confirmation", "yes"));
        });
    }

    [PostgresFact]
    public async Task TenantHealthRequiresCurrentSchemaAndAnAdmissionLimit()
    {
        await WithPolicyBrowserAsync(async (browser, _, policies) =>
        {
            var health = policies[..^"policies".Length] + "health";
            using var missingLimit = await browser.GetAsync(health);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, missingLimit.StatusCode);
            await using var configure = database.CreateCommand(
                "UPDATE tenant_identity SET pending_job_limit = 1 WHERE singleton");
            Assert.Equal(1, await configure.ExecuteNonQueryAsync());
            using var healthy = await browser.GetAsync(health);
            Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);

            await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
            var form = await browser.GetStringAsync("/");
            using var full = await PostAssessmentAsync(browser, FormValue(form, "requestKey"),
                FormValue(form, "__RequestVerificationToken"));
            Assert.Equal(HttpStatusCode.TooManyRequests, full.StatusCode);
            Assert.Equal(1, await CountJobsAsync());

            await using var drift = database.CreateCommand(
                "ALTER FUNCTION record_assessment_access(uuid,uuid,uuid,uuid,text) RENAME TO old_assessment_access");
            await drift.ExecuteNonQueryAsync();
            using var unavailable = await browser.GetAsync(health);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        });
    }

    [PostgresFact]
    public async Task BrowserRenewsIdleSessionOnlyAfterAuthorizedInteraction()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            var job = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
            var status = $"/organizations/{organization}/assessments/{job}";
            await using var setActivity = management.CreateCommand(
                "UPDATE session SET started_at = clock_timestamp() - interval '1 hour', last_activity_at = clock_timestamp() - @age RETURNING last_activity_at");
            setActivity.Parameters.AddWithValue("age", TimeSpan.FromMinutes(20));
            var prior = Assert.IsType<DateTime>(await setActivity.ExecuteScalarAsync());
            await using var current = management.CreateCommand("SELECT last_activity_at FROM session");

            using var automatic = await browser.GetAsync(status);
            Assert.Equal(HttpStatusCode.OK, automatic.StatusCode);
            Assert.Equal(prior, await current.ExecuteScalarAsync());

            var foreign = $"/organizations/{Guid.NewGuid()}/assessments/{job}";
            using var denied = await NavigateAsync(foreign);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.Equal(prior, await current.ExecuteScalarAsync());

            using var userNavigation = await NavigateAsync(status);
            Assert.Equal(HttpStatusCode.OK, userNavigation.StatusCode);
            Assert.True(Assert.IsType<DateTime>(await current.ExecuteScalarAsync()) > prior);

            setActivity.Parameters["age"].Value = TimeSpan.FromMinutes(31);
            var expired = Assert.IsType<DateTime>(await setActivity.ExecuteScalarAsync());
            using var needsSignIn = await NavigateAsync(status);
            Assert.Contains(needsSignIn.StatusCode, new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized });
            Assert.Equal(expired, await current.ExecuteScalarAsync());

            // A successful response can finish after the old idle boundary. Renewal uses the
            // timestamp of the already validated request and still honors concurrent revocation.
            await using var idQuery = management.CreateCommand("SELECT session_id FROM session");
            var sessionId = Assert.IsType<Guid>(await idQuery.ExecuteScalarAsync());
            var access = new Sc02AccessStore(management);
            var validatedAt = expired.AddMinutes(29);
            await access.RecordSessionActivityAsync(requester.AccountId, sessionId, validatedAt, default);
            Assert.Equal(validatedAt, await current.ExecuteScalarAsync());
            await access.RevokeSessionAsync(requester.AccountId, sessionId, default);
            await access.RecordSessionActivityAsync(requester.AccountId, sessionId, validatedAt.AddSeconds(1), default);
            Assert.Equal(validatedAt, await current.ExecuteScalarAsync());

            async Task<HttpResponseMessage> NavigateAsync(string path)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add("Sec-Fetch-Mode", "navigate");
                request.Headers.Add("Sec-Fetch-User", "?1");
                return await browser.SendAsync(request);
            }
        });
    }

    [PostgresFact]
    public async Task FailedSessionActivityWriteDoesNotHideCommittedPolicyApproval()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var editor = await browser.GetStringAsync(policies + "/new");
            using var review = await ReviewPolicyAsync(browser, policies, FormValue(editor, "__RequestVerificationToken"),
                "Committed despite activity failure", "2");
            var confirmation = await review.Content.ReadAsStringAsync();
            await using var age = management.CreateCommand("""
                UPDATE session SET last_activity_at = statement_timestamp() - interval '20 minutes' RETURNING last_activity_at;
                """);
            var prior = Assert.IsType<DateTime>(await age.ExecuteScalarAsync());
            await using var fault = management.CreateCommand("""
                CREATE FUNCTION reject_activity_update() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'fixture activity write failed';
                END;
                $$;
                CREATE TRIGGER reject_activity_update BEFORE UPDATE OF last_activity_at ON session
                    FOR EACH ROW EXECUTE FUNCTION reject_activity_update();
                """);
            await fault.ExecuteNonQueryAsync();

            using var accepted = await ApprovePolicyAsync(browser, policies, confirmation);
            Assert.Contains("Committed despite activity failure", await browser.GetStringAsync(policies));
            Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);

            await using var activity = management.CreateCommand("SELECT last_activity_at FROM session");
            Assert.Equal(prior, await activity.ExecuteScalarAsync());
        });
    }

    [PostgresFact]
    public async Task WebhookComparisonUsesSavedSettingsWhenTheViolationAndCountStayTheSame()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            await using (var setup = database.CreateCommand("""
                UPDATE policy_version SET requirements = '{"SC-20":{"requireSecureTransport":true}}';
                UPDATE assessment_scope SET selection = selection || '{"checkId":"SC-20"}';
                """))
                await setup.ExecuteNonQueryAsync();

            var usesHttps = false;
            var github = new BranchGitHub("main")
            {
                BeforeRead = request => Task.FromResult<HttpResponseMessage?>(
                    request.RequestUri!.AbsolutePath.EndsWith("/hooks", StringComparison.Ordinal)
                    ? new(HttpStatusCode.OK)
                    {
                        Content = new StringContent(usesHttps
                            ? """[{"id":5,"active":true,"config":{"url":"https://fixture.invalid/hook","insecure_ssl":"1"}}]"""
                            : """[{"id":5,"active":true,"config":{"url":"http://fixture.invalid/hook","insecure_ssl":"0"}}]""")
                    } : null)
            };
            using var http = new HttpClient(github);
            using var key = RSA.Create(2048);
            var jobs = new Sc02AssessmentJobStore(database);
            var results = new Sc02AssessmentResultStore(database);
            var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
                results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "fixture", key));

            var first = await PublishAsync();
            usesHttps = true;
            var changed = await PublishAsync();
            var same = await PublishAsync();

            var root = $"/organizations/{organization}/assessments/{changed}/compare";
            Assert.Contains("اختلفت القراءة أو الحكم ضمن الشرط نفسه", await browser.GetStringAsync($"{root}?other={first}"));
            Assert.Contains("تطابقت القراءة والحكم ضمن الشرط نفسه", await browser.GetStringAsync($"{root}?other={same}"));

            async Task<Guid> PublishAsync()
            {
                var id = await AcceptJobAsync(jobs, NewRequest());
                Assert.True(await worker.RunNextAsync());
                var job = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(id));
                Assert.Equal("Completed", job.Status);
                Assert.Equal("Violated", job.Result!.Value.GetProperty("verdict").GetString());
                return id;
            }
        });
    }

    [PostgresFact]
    public async Task DependabotComparisonKeepsOverdueChangesAndIgnoresCollectionClockDrift()
    {
        await WithPolicyBrowserAsync(async (browser, _, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            using var policy = JsonDocument.Parse("""{"maxAgeDays":{"high":7},"states":["open"]}""");
            await using (var setup = database.CreateCommand("""
                UPDATE policy_version SET requirements = jsonb_build_object('SC-23', @requirement::jsonb);
                UPDATE assessment_scope SET selection = selection || '{"checkId":"SC-23"}';
                """))
            {
                setup.Parameters.AddWithValue("requirement", policy.RootElement.GetRawText());
                await setup.ExecuteNonQueryAsync();
            }

            var collectedAt = DateTime.UtcNow.AddHours(-1);
            var createdAt = new[] { collectedAt.AddDays(-8), collectedAt.AddDays(-7).AddMinutes(1) };
            var jobs = new Sc02AssessmentJobStore(database);
            var leases = new Sc02AssessmentLeaseStore(database);
            var results = new Sc02AssessmentResultStore(database);
            var first = await PublishAsync(collectedAt, [1]);
            var changed = await PublishAsync(collectedAt.AddMinutes(2), [1, 2]);
            var same = await PublishAsync(collectedAt.AddMinutes(3), [1, 2]);
            var root = $"/organizations/{organization}/assessments/{changed}/compare";

            Assert.Contains("اختلفت القراءة أو الحكم ضمن الشرط نفسه", await browser.GetStringAsync($"{root}?other={first}"));
            Assert.Contains("تطابقت القراءة والحكم ضمن الشرط نفسه", await browser.GetStringAsync($"{root}?other={same}"));

            async Task<Guid> PublishAsync(DateTime at, int[] overdue)
            {
                const long repository = 9000000123;
                var job = await AcceptJobAsync(jobs, NewRequest());
                var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(
                    job, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
                Assert.Equal("repository", await leases.TryPinRepositoryAsync(lease, repository, default));
                var fields = JsonSerializer.SerializeToElement(new
                {
                    items = createdAt.Select((created, i) => new
                    {
                        number = i + 1, state = "open", severity = "high", createdAt = created,
                        ageDays = (at - created).TotalDays, deadlineDays = 7, evaluatedAt = at
                    })
                });
                var observed = JsonSerializer.SerializeToElement(new { observedCount = 2, violatingIds = overdue });
                Assert.True(await results.PublishAsync(lease, new Sc02Publication(policyVersionId, repository, 7000000042,
                    "repository", null, null, "Violated", "CatalogRequirementViolated", "Fixture", true, at, at,
                    [new("DependabotAlerts", "/dependabot/alerts", fields, null, at, "Succeeded", 200)],
                    CheckId: "SC-23", CatalogExpected: policy.RootElement, CatalogObserved: observed)));
                return job;
            }
        });
    }

    [PostgresTheory]
    [InlineData("private", "public")]
    [InlineData("public", "private")]
    public async Task ForkApprovalReverificationAndPlansStayBoundToTheOriginalQuestion(string initial, string other)
    {
        await using (var setup = database.CreateCommand("""
            UPDATE policy_version SET requirements = '{"SC-17":{"privateApproval":true,"publicApproval":"all_external_contributors"}}';
            UPDATE assessment_scope SET selection = selection || '{"checkId":"SC-17"}';
            """))
            await setup.ExecuteNonQueryAsync();

        var visibility = initial;
        var compliant = false;
        using var http = new HttpClient(new BranchGitHub("main")
        {
            BeforeRead = request =>
            {
                object payload = request.RequestUri!.AbsolutePath switch
                {
                    "/repos/example-org/example-repo" => new { id = 9000000123L, owner = new { id = 7000000042L }, visibility },
                    "/repos/example-org/example-repo/actions/permissions" => new { enabled = true },
                    "/orgs/example-org/actions/permissions" => new { enabled_repositories = "all" },
                    var path when path.EndsWith("/fork-pr-workflows-private-repos", StringComparison.Ordinal) =>
                        new { run_workflows_from_fork_pull_requests = true, require_approval_for_fork_pr_workflows = compliant },
                    var path when path.EndsWith("/fork-pr-contributor-approval", StringComparison.Ordinal) =>
                        new { approval_policy = compliant ? "all_external_contributors" : "first_time_contributors" },
                    var path => throw new InvalidOperationException(path)
                };
                return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload)) });
            }
        });
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(http));
        var jobs = new Sc02AssessmentJobStore(database);
        var leases = new Sc02AssessmentLeaseStore(database);
        var findings = new FindingStore(database);
        var results = new Sc02AssessmentResultStore(database);
        var plans = new RepairPlanStore(database);
        var baseline = await AcceptJobAsync(jobs, NewRequest());
        var original = await Evaluate(baseline);
        Assert.Equal("Violated", original.Verdict);
        var tracked = Assert.Single(await findings.ReadListAsync(baseline, default));
        var objectives = new RepairObjectives([], false, [], false, false, 0, 0, 0,
            PolicyPlan: new(baseline, [new(baseline, true, false, false)], []));
        Assert.True(await plans.ApproveObjectivesAsync(baseline, requester.AccountId, 0, objectives, default));
        var version = Assert.Single(await plans.ReadObjectivesAsync(baseline, default));
        var plan = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedRepairAsync(requester,
            new(Guid.NewGuid(), baseline, version.Id), connectionId, 7000000042, default));
        var lease = await Claim(plan.JobId);
        var proposed = PolicyRepairPlanner.Plan((await plans.ReadPlanObjectivesAsync(plan.JobId, default))!.PolicyPlan!);
        Assert.Equal("Repaired", proposed.Status);
        Assert.True(await plans.PublishAsync(lease, JsonSerializer.SerializeToElement(proposed, JsonSerializerOptions.Web), default));

        visibility = other;
        compliant = true;
        var changed = await Recheck();
        Assert.NotEqual(original.Question, changed.Question);
        var comparison = Assert.Single(await findings.ReadComparisonsAsync(changed.JobId, default));
        Assert.Equal("NonEquivalentAssessment", comparison.Reason);
        Assert.Equal("Inconclusive", comparison.Outcome);
        Assert.False(comparison.Applied);
        Assert.Null(comparison.EvidenceId);
        Assert.Equal("Open", (await findings.ReadAsync(tracked.Id, default))!.Finding.Status);
        var proof = Assert.Single(await plans.ReadPolicyVerificationAsync(plan.JobId, default));
        Assert.Equal("ChangedBasis", proof.Outcome);
        Assert.Equal("Unverified", proof.Effect);

        visibility = "internal";
        var unknown = await Recheck("Inconclusive");
        Assert.Equal("InsufficientEvidence", Assert.Single(await findings.ReadComparisonsAsync(unknown.JobId, default)).Reason);
        Assert.Equal("Inconclusive", Assert.Single(await plans.ReadPolicyVerificationAsync(plan.JobId, default)).Outcome);

        visibility = other;
        compliant = false;
        var separate = await Recheck("Violated");
        Assert.False(Assert.Single(await findings.ReadComparisonsAsync(separate.JobId, default)).Applied);
        var otherFinding = Assert.Single(await findings.ReadListAsync(separate.JobId, default));
        Assert.NotEqual(tracked.Id, otherFinding.Id);
        visibility = initial;
        compliant = true;
        var same = await Recheck();
        Assert.Equal(original.Question, same.Question);
        Assert.True(Assert.Single(await findings.ReadComparisonsAsync(same.JobId, default)).Applied);
        Assert.Equal("VerifiedResolved", (await findings.ReadAsync(tracked.Id, default))!.Finding.Status);
        Assert.Equal("Open", (await findings.ReadAsync(otherFinding.Id, default))!.Finding.Status);
        Assert.Equal("Observed", Assert.Single(await plans.ReadPolicyVerificationAsync(plan.JobId, default)).Effect);

        async Task<AssessmentJobLease> Claim(Guid id) => Assert.IsType<AssessmentJobLease>(
            await leases.TryClaimAuthorizedAsync(id, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));

        async Task<ReportItem> Evaluate(Guid job)
        {
            var active = await Claim(job);
            var run = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, active, "fixture"));
            Assert.True(await runner.PublishAsync(results, active, run));
            return Assert.Single(await results.ReadReportItemsAsync(job, default));
        }

        async Task<ReportItem> Recheck(string expectedVerdict = "Satisfied")
        {
            var fresh = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedReverificationAsync(
                requester, new(Guid.NewGuid(), baseline, null), connectionId, 7000000042, default));
            var item = await Evaluate(fresh.JobId);
            Assert.Equal(expectedVerdict, item.Verdict);
            return item;
        }
    }

    [PostgresFact]
    public async Task CodeScanningComparisonSeparatesElapsedTimeFromAnalysisAndVerdictChanges()
    {
        await WithPolicyBrowserAsync(async (browser, _, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            using var policy = JsonDocument.Parse("""{"toolName":"CodeQL","category":"/language:csharp","maxAgeDays":7}""");
            await using var setup = database.CreateCommand("""
                UPDATE policy_version SET requirements = jsonb_build_object('SC-24', @requirement::jsonb);
                UPDATE assessment_scope SET selection = selection || '{"checkId":"SC-24"}';
                """);
            setup.Parameters.AddWithValue("requirement", policy.RootElement.GetRawText());
            await setup.ExecuteNonQueryAsync();
            var at = DateTime.UtcNow.AddDays(-3);
            var created = at.AddDays(-6);
            var jobs = new Sc02AssessmentJobStore(database);
            var leases = new Sc02AssessmentLeaseStore(database);
            var results = new Sc02AssessmentResultStore(database);
            var first = await PublishAsync(at, 42, created, "Satisfied");
            var elapsed = await PublishAsync(at.AddHours(12), 42, created, "Satisfied", latestSuccess: 42);
            var stale = await PublishAsync(at.AddDays(2), 42, created, "Violated");
            var newAnalysis = await PublishAsync(at.AddHours(12), 43, at, "Satisfied");
            var olderSuccess = await PublishAsync(at.AddHours(12), 43, at, "Violated", latestSuccess: 42);
            var anotherSuccess = await PublishAsync(at.AddHours(13), 43, at, "Violated", latestSuccess: 41);
            var clean = await PublishAsync(at, 42, created, "Satisfied", latestSuccess: 42, warning: false);
            var warned = await PublishAsync(at, 42, created, "Satisfied", latestSuccess: 42, warning: true);
            var root = $"/organizations/{organization}/assessments/{first}/compare";

            var elapsedOnly = await browser.GetStringAsync($"{root}?other={elapsed}");
            Assert.Contains("تغيّر العمر المنقضي في الحقول المشتركة", elapsedOnly);
            Assert.Contains("تعذرت مقارنة سجل آخر نجاح", elapsedOnly);
            Assert.Contains("6.5", elapsedOnly);
            Assert.Contains("اختلفت القراءة أو الحكم ضمن الشرط نفسه", await browser.GetStringAsync($"{root}?other={stale}"));
            Assert.Contains("اختلفت القراءة أو الحكم ضمن الشرط نفسه", await browser.GetStringAsync($"{root}?other={newAnalysis}"));
            Assert.Contains("اختلفت القراءة أو الحكم ضمن الشرط نفسه", await browser.GetStringAsync(
                $"/organizations/{organization}/assessments/{olderSuccess}/compare?other={anotherSuccess}"));

            var warningChanged = await browser.GetStringAsync(
                $"/organizations/{organization}/assessments/{clean}/compare?other={warned}");
            Assert.Contains("اختلفت القراءة أو الحكم ضمن الشرط نفسه", warningChanged);
            Assert.Contains("وجود تحذير في التحليل", warningChanged);
            Assert.Contains("تعذرت مقارنة تحذير التحليل", await browser.GetStringAsync($"{root}?other={warned}"));

            async Task<Guid> PublishAsync(DateTime collected, int id, DateTime analyzed, string verdict,
                int? latestSuccess = null, bool? warning = null)
            {
                const long repository = 9000000123;
                const string branch = "refs/heads/main";
                var job = await AcceptJobAsync(jobs, NewRequest());
                var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(
                    job, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
                Assert.Equal(branch, await leases.TryPinBranchAsync(lease, repository, branch));
                var ageDays = (collected - analyzed).TotalDays;
                var fields = new Dictionary<string, object>
                {
                    ["id"] = id, ["created"] = analyzed, ["failed"] = latestSuccess is not null && verdict == "Violated",
                    ["ageDays"] = ageDays
                };
                if (latestSuccess is { } success) fields["latestSuccess"] = new { id = success, created };
                if (warning.HasValue) fields["warningPresent"] = warning.Value;
                var observed = JsonSerializer.SerializeToElement(fields);
                Assert.True(await results.PublishAsync(lease, new Sc02Publication(policyVersionId, repository, 7000000042,
                    branch, null, null, verdict, "CatalogRequirement", "Fixture", true, collected, collected,
                    [new("CodeScanningAnalyses", "/code-scanning/analyses", observed, null, collected, "Succeeded", 200)],
                    CheckId: "SC-24", CatalogExpected: policy.RootElement, CatalogObserved: observed)));
                return job;
            }
        });
    }

    [PostgresFact]
    public async Task AuditPagesReachOlderEventsAcrossBothDatabasesWithNoDuplicates()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            await using (var seed = management.CreateCommand("""
                INSERT INTO management_audit_event
                    (audit_event_id, organization_id, actor_account_id, action, target_kind, target_key, occurred_at)
                SELECT lpad(i::text, 32, '0')::uuid, @org, @actor, 'administrative', 'fixture',
                    'audit-management-' || i, '2026-01-01T00:00:00Z' FROM generate_series(1, 60) i
                """))
            {
                seed.Parameters.AddWithValue("org", organization);
                seed.Parameters.AddWithValue("actor", requester.AccountId);
                await seed.ExecuteNonQueryAsync();
            }

            await using (var seed = database.CreateCommand("""
                INSERT INTO tenant_audit_event
                    (audit_event_id, actor_account_id, action, target_kind, target_key, occurred_at)
                SELECT lpad(i::text, 32, '0')::uuid, @actor, 'tenant', 'fixture',
                    'audit-tenant-' || i, '2026-01-01T00:00:00Z' FROM generate_series(1, 60) i
                """))
            {
                seed.Parameters.AddWithValue("actor", requester.AccountId);
                await seed.ExecuteNonQueryAsync();
            }

            var path = $"/organizations/{organization}/audit";
            var first = await browser.GetStringAsync(path);
            var next = Regex.Match(first, "href='([^']+before=[^']+)'");
            Assert.True(next.Success);
            var nextPath = WebUtility.HtmlDecode(next.Groups[1].Value);
            var older = await browser.GetStringAsync(nextPath);
            Assert.DoesNotContain("إجراءات أقدم", older);
            var events = Regex.Matches(first + older, @"audit-(?:tenant|management)-[0-9]+").Select(match => match.Value).ToArray();
            Assert.Equal(120, events.Length);
            Assert.Equal(120, events.Distinct().Count());

            await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
            using var denied = await browser.GetAsync(nextPath);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        });
    }

    [PostgresFact]
    public async Task RepositoryPoliciesRoundTripThroughDomainFields()
    {
        await WithPolicyBrowserAsync(async (browser, _, policies) =>
        {
            var fields = new List<(string, string)> { ("name", "Repository controls"), ("intent", "review") };
            for (var number = 11; number <= 24; number++)
                fields.Add(($"use-SC-{number}", "on"));
            fields.AddRange([
                ("SC-11-permissions", "read"), ("SC-12-allowApproval", "false"), ("SC-12-allowDisabled", "false"),
                ("SC-13-allowedActions", "selected"), ("SC-13-verifiedAllowed", "false"), ("SC-13-githubOwnedAllowed", "true"),
                ("SC-14-requireShaPinning", "true"), ("SC-15-allowSecrets", "false"), ("SC-16-allowWriteToken", "false"),
                ("SC-17-privateApproval", "true"), ("SC-19-visibility", "private"), ("SC-20-requireSecureTransport", "true"),
                ("SC-21-enabled", "true"), ("SC-22-enabled", "true"), ("SC-23-critical", "7"), ("SC-23-states", "open"),
                ("SC-24-toolName", "CodeQL"), ("SC-24-category", "backend"), ("SC-24-maxAgeDays", "14")
            ]);
            var editor = await browser.GetStringAsync(policies + "/new");
            using var preview = await ScopeFormAsync(browser, policies, editor, fields.ToArray());
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            using var saved = await ApprovePolicyAsync(browser, policies, await preview.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            var path = saved.Headers.Location!.OriginalString;
            var version = await new PolicyVersionStore(database).ReadAsync(Guid.Parse(path.Split('/')[^1]), default);
            var settings = version!.Requirements;
            Assert.Equal(14, settings.EnumerateObject().Count());
            Assert.False(settings.GetProperty("SC-11").TryGetProperty("allowDisabled", out var missing));
            Assert.False(settings.GetProperty("SC-12").GetProperty("allowDisabled").GetBoolean());
            Assert.Empty(settings.GetProperty("SC-13").GetProperty("patternsAllowed").EnumerateArray());
            Assert.Empty(settings.GetProperty("SC-18").GetProperty("approvedWriteKeyIds").EnumerateArray());
            Assert.Equal(7, settings.GetProperty("SC-23").GetProperty("maxAgeDays").GetProperty("critical").GetInt32());
            var edit = await browser.GetStringAsync(path + "/edit");
            Assert.Contains("value='selected' selected", edit);
            Assert.Contains("value='open' selected", edit);
            Assert.Contains("value='CodeQL'", edit);
        });
    }

    [PostgresFact]
    public async Task CatalogBranchCheckRunsFromAnApprovedScopeAndReverifiesItsFinding()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            const long repository = 9000000123;
            var organization = Guid.Parse(policies.Split('/')[2]);
            var editor = await browser.GetStringAsync(policies + "/new");
            using var invalid = await ScopeFormAsync(browser, policies, editor, ("intent", "review"),
                ("name", "Catalog policy"), ("statusCheckApps", "build=invalid"));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var review = await ScopeFormAsync(browser, policies, editor, ("intent", "review"),
                ("name", "Catalog policy"), ("blockBranchDeletion", "true"), ("statusContexts", "build\nscan"),
                ("checkContext", "build"), ("checkAppId", "55"), ("use-SC-19", "on"), ("SC-19-visibility", "private"));
            Assert.Equal(HttpStatusCode.OK, review.StatusCode);
            using var approved = await ApprovePolicyAsync(browser, policies, await review.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
            var policy = (await new PolicyVersionStore(database).ListAsync(default)).First();
            Assert.True(AssessmentScopeStore.PolicySupports(policy, "SC-04"));
            Assert.True(AssessmentScopeStore.PolicySupports(policy, "SC-05"));
            Assert.True(AssessmentScopeStore.PolicySupports(policy, "SC-06"));
            Assert.True(AssessmentScopeStore.PolicySupports(policy, "SC-19"));
            Assert.False(AssessmentScopeStore.PolicySupports(policy, "SC-09"));

            var scope = Guid.NewGuid();
            var scopes = new AssessmentScopeStore(database);
            var connection = Assert.Single(await scopes.ListActiveConnectionsAsync(default));
            Assert.Equal(1L, await scopes.SaveAsync(scope, 0, connection, policy.Id, "Deletion check",
                new([repository], ["SC-04", "SC-19"]), requester.AccountId, default));
            var scopePage = $"/organizations/{organization}/scopes/{scope}";
            Assert.Contains("مجهولة لهذا النطاق وإصدار السياسة", await browser.GetStringAsync(scopePage));
            var jobs = new Sc02AssessmentJobStore(database);
            var original = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedAsync(requester,
                new(Guid.NewGuid(), scope, 1)));
            var deletionBlocked = false;
            var repositoryPrivate = false;
            var github = new BranchGitHub("main")
            {
                BeforeRead = request => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath switch
                {
                    "/repositories/9000000123" => new(HttpStatusCode.OK) { Content = new StringContent(
                        """{"id":9000000123,"name":"example-repo","owner":{"id":7000000042,"login":"example-org"},"default_branch":"main"}""") },
                    "/repos/example-org/example-repo" => new(HttpStatusCode.OK) { Content = new StringContent(
                        repositoryPrivate
                            ? """{"id":9000000123,"owner":{"id":7000000042},"default_branch":"main","visibility":"private"}"""
                            : """{"id":9000000123,"owner":{"id":7000000042},"default_branch":"main","visibility":"public"}""") },
                    "/repos/example-org/example-repo/branches/main" => new(HttpStatusCode.OK) { Content = new StringContent(
                        """{"name":"main","protected":true,"protection":{"enabled":true}}""") },
                    "/repos/example-org/example-repo/rules/branches/main" => new(HttpStatusCode.OK) { Content = new StringContent("[]") },
                    "/repos/example-org/example-repo/branches/main/protection" => new(HttpStatusCode.OK) { Content = new StringContent(
                        deletionBlocked ? """{"allow_deletions":{"enabled":false}}""" : """{"allow_deletions":{"enabled":true}}""") },
                    _ => null
                })
            };
            using var http = new HttpClient(github);
            using var key = RSA.Create(2048);
            var results = new Sc02AssessmentResultStore(database);
            var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
                results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "fixture", key));
            Assert.True(await worker.RunNextAsync());
            Assert.True(await worker.RunNextAsync());
            Assert.Contains("مكتملة 1 · ناقصة أو تعذرت 0", await browser.GetStringAsync(scopePage));
            var report = (await results.ReadAsync(original.JobId))!.Result!.Value;
            Assert.Equal(policy.Id, report.GetProperty("policyVersionId").GetGuid());
            Assert.Equal("SC-04", report.GetProperty("check").GetString());
            var branchEvidence = report.GetProperty("evidence").EnumerateArray()
                .Where(row => row.GetProperty("source").GetString() == "Branch").ToArray();
            Assert.Equal(2, branchEvidence.Length);
            Assert.All(branchEvidence, row =>
            {
                Assert.EndsWith("/branches/main", row.GetProperty("reference").GetString());
                Assert.True(row.GetProperty("collectedAt").GetDateTime() > DateTime.UnixEpoch);
            });
            Assert.Equal("Violated", report.GetProperty("verdict").GetString());
            Assert.True(report.GetProperty("required").GetProperty("blockBranchDeletion").GetBoolean());
            var findings = new FindingStore(database);
            var finding = Assert.Single(await findings.ReadListAsync(original.JobId, default));
            await using var findRepositoryJob = database.CreateCommand("""
                SELECT job_id FROM work_job WHERE scope_run_id = @scope_run
                    AND input_snapshot #>> '{target,checkId}' = 'SC-19'
                """);
            findRepositoryJob.Parameters.AddWithValue("scope_run", original.JobId);
            var repositoryJob = Assert.IsType<Guid>(await findRepositoryJob.ExecuteScalarAsync());
            var repositoryReport = (await results.ReadAsync(repositoryJob))!.Result!.Value;
            Assert.Equal("Violated", repositoryReport.GetProperty("verdict").GetString());
            Assert.Equal("repository", repositoryReport.GetProperty("branch").GetString());
            Assert.Equal("public", repositoryReport.GetProperty("observed").GetString());
            var repositoryFinding = Assert.Single(await findings.ReadListAsync(repositoryJob, default));
            await using var findingScope = database.CreateCommand("""
                SELECT scope_kind FROM finding WHERE finding_id = @finding
                """);
            findingScope.Parameters.AddWithValue("finding", repositoryFinding.Id);
            Assert.Equal("Repository", await findingScope.ExecuteScalarAsync());

            deletionBlocked = true;
            var replay = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedReverificationAsync(requester,
                new(Guid.NewGuid(), original.JobId, finding.Id), connectionId, 7000000042L, default));
            Assert.True(await worker.RunNextAsync());
            var fresh = (await results.ReadAsync(replay.JobId))!.Result!.Value;
            Assert.Equal("Satisfied", fresh.GetProperty("verdict").GetString());
            Assert.Equal("VerifiedResolved", (await findings.ReadAsync(finding.Id, default))!.Finding.Status);
            Assert.True(JsonElement.DeepEquals(report, (await results.ReadAsync(original.JobId))!.Result!.Value));

            using var alternativeSettings = JsonDocument.Parse("""{"SC-19":{"visibility":"public"}}""");
            var alternatePolicy = Guid.NewGuid();
            Assert.Equal(alternatePolicy, await new PolicyVersionStore(database).ApproveAsync(policy.Id, "Public repository policy",
                requester.AccountId, alternativeSettings.RootElement, default, alternatePolicy));
            var alternative = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedReverificationAsync(requester,
                new(Guid.NewGuid(), repositoryJob, repositoryFinding.Id, PolicyVersionId: alternatePolicy), connectionId, 7000000042L, default));
            Assert.True(await worker.RunNextAsync());
            var alternativeReport = (await results.ReadAsync(alternative.JobId))!.Result!.Value;
            Assert.Equal("Satisfied", alternativeReport.GetProperty("verdict").GetString());
            Assert.Equal(alternatePolicy, alternativeReport.GetProperty("policyVersionId").GetGuid());
            Assert.Equal("Open", (await findings.ReadAsync(repositoryFinding.Id, default))!.Finding.Status);

            repositoryPrivate = true;
            var repositoryReplay = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedReverificationAsync(requester,
                new(Guid.NewGuid(), repositoryJob, repositoryFinding.Id), connectionId, 7000000042L, default));
            Assert.True(await worker.RunNextAsync());
            var freshRepository = (await results.ReadAsync(repositoryReplay.JobId))!.Result!.Value;
            Assert.Equal("Satisfied", freshRepository.GetProperty("verdict").GetString());
            Assert.Equal("VerifiedResolved", (await findings.ReadAsync(repositoryFinding.Id, default))!.Finding.Status);
            Assert.True(JsonElement.DeepEquals(repositoryReport, (await results.ReadAsync(repositoryJob))!.Result!.Value));

            var reportRoot = $"/organizations/{organization}/assessments/{repositoryJob}";
            var changedPolicy = await browser.GetStringAsync($"{reportRoot}/compare?other={alternative.JobId}");
            Assert.Contains("اختلف شرط السياسة", changedPolicy);
            var comparable = await browser.GetStringAsync($"{reportRoot}/compare?other={repositoryReplay.JobId}");
            Assert.Contains("اختلفت القراءة أو الحكم ضمن الشرط نفسه", comparable);
            Assert.Contains("#evidence-", comparable);
            var digital = await browser.GetStringAsync($"{reportRoot}/report?other={repositoryReplay.JobId}");
            Assert.Contains("تقرير التقييم", digital);
            Assert.Contains("مقارنة التقرير", digital);
            Assert.Contains(policy.Id.ToString(), digital);
            using var unknown = await browser.GetAsync($"{reportRoot}/report?other={Guid.NewGuid()}");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

            var scopeReport = await browser.GetStringAsync($"/organizations/{organization}/assessments/{original.JobId}/report");
            Assert.Contains($"/assessments/{repositoryJob}#evidence-", scopeReport);
            Assert.Contains($"/findings/{repositoryFinding.Id}", scopeReport);
            Assert.Contains("المقروء <bdi>عام</bdi>", scopeReport);
            Assert.Contains("نافذة الجمع", scopeReport);

            Assert.Contains("evidence-", await browser.GetStringAsync(reportRoot));
            var auditPath = $"/organizations/{organization}/audit";
            var audit = await browser.GetStringAsync(auditPath);
            Assert.Contains("view_evidence", audit);
            Assert.Contains("compare_assessments", audit);
            var events = await results.ReadAssessmentAuditAsync(null, 100, default);
            Assert.Contains(events, item => item.Action == "view_evidence" && item.Actor == requester.AccountId
                && item.TargetKey == repositoryJob.ToString());
            Assert.Contains(events, item => item.Action == "compare_assessments" && item.Actor == requester.AccountId
                && item.TargetKey == $"{repositoryJob}/{repositoryReplay.JobId}");
            Assert.Contains("view_report", audit);
            Assert.Contains("request_reverification", audit);
            Assert.Contains($"href='/organizations/{organization}/members'", audit);
            var findingsPage = await browser.GetStringAsync($"/organizations/{organization}/findings");
            Assert.Contains(repository.ToString(), findingsPage);
            Assert.Contains("تقييد حذف الفرع", findingsPage);
            Assert.Contains("ظهور المستودع", findingsPage);
            await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
            var evaluatorPage = await browser.GetStringAsync($"/organizations/{organization}/findings");
            Assert.Contains($"href='/organizations/{organization}/scopes'", evaluatorPage);
            Assert.DoesNotContain($"href='{auditPath}'", evaluatorPage);
            Assert.DoesNotContain($"href='/organizations/{organization}/members'", evaluatorPage);
            using var hiddenAudit = await browser.GetAsync(auditPath);
            Assert.Equal(HttpStatusCode.NotFound, hiddenAudit.StatusCode);
            await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
            Assert.Contains("view_report", await browser.GetStringAsync(auditPath));
        }, presetScope: false);
    }

    [PostgresFact]
    public async Task JointPlanPinsSiblingEvidenceAndDistinguishesKeyRemovalFromCompliance()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            var policy = Guid.NewGuid();
            using var settings = JsonDocument.Parse("""{"SC-18":{"approvedWriteKeyIds":[]},"SC-20":{"requireSecureTransport":true},"SC-21":{"enabled":true},"SC-22":{"enabled":true}}""");
            await new PolicyVersionStore(database).ApproveAsync(null, "Release repository", requester.AccountId,
                settings.RootElement, default, policy);
            var scopes = new AssessmentScopeStore(database);
            var connection = Assert.Single(await scopes.ListActiveConnectionsAsync(default));
            var scope = Guid.NewGuid();
            await scopes.SaveAsync(scope, 0, connection, policy, "Release", new([9000000123], ["SC-18", "SC-20", "SC-21", "SC-22"]),
                requester.AccountId, default);
            string keys = """[{"id":7,"read_only":false}]""";
            string hooks = """[{"id":12,"active":true,"config":{"url":"http://sink.invalid/","insecure_ssl":"1"}}]""";
            var github = new BranchGitHub("main")
            {
                BeforeRead = request =>
                {
                    var json = request.RequestUri!.AbsolutePath switch
                    {
                        "/repositories/9000000123" => """{"id":9000000123,"name":"example-repo","owner":{"id":7000000042,"login":"example-org"},"default_branch":"main"}""",
                        "/repos/example-org/example-repo" => """{"id":9000000123,"owner":{"id":7000000042},"visibility":"private","security_and_analysis":{"secret_scanning":{"status":"disabled"},"secret_scanning_push_protection":{"status":"disabled"}}}""",
                        "/repos/example-org/example-repo/keys" => keys,
                        "/repos/example-org/example-repo/hooks" => hooks,
                        _ => null
                    };
                    return Task.FromResult<HttpResponseMessage?>(json is null ? null : new(HttpStatusCode.OK) { Content = new StringContent(json) });
                }
            };
            using var http = new HttpClient(github);
            using var key = RSA.Create(2048);
            await using var workerDb = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { Options = $"-c role={schema}_worker" }.ConnectionString);
            var access = new Sc02AccessStore(management);
            using var collectionSlot = new SemaphoreSlim(1);
            var leases = new Sc02AssessmentLeaseStore(workerDb);
            var worker = new Sc02QueueProcessor(organization, access, leases, new Sc02AssessmentResultStore(workerDb),
                new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "fixture", key), collectionSlot);
            var jobs = new Sc02AssessmentJobStore(database);
            var root = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedAsync(requester, new(Guid.NewGuid(), scope, 1)));
            for (int i = 0; i < 3; i++) Assert.True(await worker.RunNextAsync());
            var store = new RepairPlanStore(database);
            var previousRevision = await ApproveWhileSiblingCompletes();
            var rows = await store.ReadPolicySourcesAsync(root.JobId, default);
            Assert.Equal(4, rows.Length);
            Assert.All(rows, r => Assert.Equal("Violated", r.Verdict));
            var deploy = rows.Single(r => r.Check == "SC-18");
            var hook = rows.Single(r => r.Check == "SC-20").JobId;
            var baseline = rows.Single(r => r.Check == "SC-22").JobId;
            var edit = $"/organizations/{organization}/assessments/{baseline}/repair";
            var page = await browser.GetStringAsync(edit);
            string operation = $"use-{deploy.JobId:N}-Deployment-Nw";
            Assert.Contains(operation, page);
            using var unknownGoal = await ScopeFormAsync(browser, edit + "/objectives", page,
                ("previousRevision",previousRevision.ToString()), ("planMode","policy"), ("policyGoal",Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Conflict, unknownGoal.StatusCode);
            using var unknownResource = await ScopeFormAsync(browser, edit + "/objectives", page,
                ("previousRevision",previousRevision.ToString()), ("planMode","policy"), ("policyGoal",deploy.JobId.ToString()),
                ($"use-{deploy.JobId:N}-Deployment-OA","release"));
            Assert.Equal(HttpStatusCode.BadRequest, unknownResource.StatusCode);
            var fields = rows.SelectMany(r => new[] { ("policyGoal", r.JobId.ToString()), ("primary-" + r.JobId, "true") })
                .Concat([("previousRevision",previousRevision.ToString()), ("planMode","policy"), ("alternative-" + deploy.JobId,"true"), (operation,"release")]).ToArray();
            using var approved = await ScopeFormAsync(browser, edit + "/objectives", page, fields);
            Assert.Equal(HttpStatusCode.Found, approved.StatusCode);
            var version = Assert.Single(await store.ReadObjectivesAsync(baseline, default), v => v.Revision == previousRevision + 1);
            Assert.Equal("release", Assert.Single(version.Specification.PolicyPlan!.Uses!).Actor);
            using var wrongBasis = await ScopeFormAsync(browser, $"/organizations/{organization}/assessments/{deploy.JobId}/repair",
                page, ("objectivesId",version.Id.ToString()), ("requestKey",Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Conflict, wrongBasis.StatusCode);
            var networkJob = await AcceptJobAsync(jobs, NewRequest());
            var url = await QueuePlan();
            var planId = Guid.Parse(url.Split('/')[^1]);
            var reads = github.Paths.Count;
            await collectionSlot.WaitAsync();
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                Assert.True(await worker.RunNextAsync(deadline.Token));
            }
            finally { collectionSlot.Release(); }
            foreach (var bucket in new long[] { connection.InstallationId, 0 })
            {
                await access.SaveGitHubCooldownAsync("fixture", bucket, DateTime.UtcNow.AddMinutes(5), default);
                var nextPlan = Guid.Parse((await QueuePlan()).Split('/')[^1]);
                Assert.True(await worker.RunNextAsync());
                Assert.Equal("Completed", (await store.ReadAsync(nextPlan, default))!.Status);
                Assert.False(await worker.RunNextAsync());
            }
            Assert.Equal(reads, github.Paths.Count);
            Assert.Equal("Queued", (await new Sc02AssessmentResultStore(database).ReadAsync(networkJob))!.Status);
            Assert.True(await leases.CancelJobAsync(networkJob, "AuthorizationRevoked", default));
            await using (var clear = management.CreateCommand("DELETE FROM github_api_cooldown WHERE app_identity = 'fixture'"))
                await clear.ExecuteNonQueryAsync();
            var detail = (await store.ReadAsync(planId, default))!.Result!.Value.Deserialize<PolicyPlanResult>(JsonSerializerOptions.Web)!;
            Assert.Equal("Repaired", detail.Status);
            Assert.Equal(5, detail.Steps.Length);
            var retire = Assert.Single(detail.Steps, s => s.Action.Check == "SC-18" && s.Action.Strategy == "alternative");
            Assert.Contains(retire.After, i => detail.Steps[i-1].Action.Strategy == "prepare");
            var push = Assert.Single(detail.Steps, s => s.Action.Check == "SC-22");
            Assert.Contains(push.After, i => detail.Steps[i-1].Action.Check == "SC-21");
            Assert.Contains("بانتظار دليل جديد", await browser.GetStringAsync(url));
            // Deliberately contradict the provider's immutable key ID contract.
            keys = """[{"id":7,"read_only":true}]""";
            await Reverify(deploy.JobId);
            var inconsistent = Assert.Single(await store.ReadPolicyVerificationAsync(planId, default));
            Assert.Equal(("Inconclusive", "Inconsistent"), (inconsistent.Outcome, inconsistent.Effect));
            // A different writable key keeps the policy violated after the planned removal succeeded.
            keys = """[{"id":8,"read_only":false}]""";
            await Reverify(deploy.JobId);
            var stillViolated = Assert.Single(await store.ReadPolicyVerificationAsync(planId, default));
            Assert.Equal(("Violated","Observed"), (stillViolated.Outcome,stillViolated.Effect));
            hooks = """[{"id":12,"active":false,"config":{"url":"http://sink.invalid/","insecure_ssl":"1"}}]""";
            await Reverify(hook);
            Assert.Contains("بطريقة تختلف عن الأثر المتوقع", await browser.GetStringAsync(url));
            hooks = """[{"id":12,"active":true,"config":{"url":"https://sink.invalid/","insecure_ssl":"0"}}]""";
            await Reverify(hook);
            var secured = Assert.Single(await store.ReadPolicyVerificationAsync(planId, default), v => v.Baseline == hook);
            Assert.Equal(("Satisfied","Observed"), (secured.Outcome,secured.Effect));
            Assert.Contains("شوهدت الحالة", await browser.GetStringAsync($"/organizations/{organization}/assessments/{baseline}/report?plan={planId}"));
            await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
            using var deniedApproval = await ScopeFormAsync(browser, edit + "/objectives", page, fields);
            Assert.Equal(HttpStatusCode.Forbidden, deniedApproval.StatusCode);
            using var differentTenant = await browser.GetAsync($"/organizations/{Guid.NewGuid()}/repair-plans/{planId}");
            Assert.Equal(HttpStatusCode.NotFound, differentTenant.StatusCode);

            var revoked = Guid.Parse((await QueuePlan()).Split('/')[^1]);
            await access.SaveGitHubCooldownAsync("fixture", 0, DateTime.UtcNow.AddMinutes(5), default);
            await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
            reads = github.Paths.Count;
            await worker.RunNextAsync();
            Assert.Equal("Cancelled", (await store.ReadAsync(revoked, default))!.Status);
            Assert.Equal(reads, github.Paths.Count);

            async Task<int> ApproveWhileSiblingCompletes()
            {
                var partial = await store.ReadPolicySourcesAsync(root.JobId, default);
                var basis = partial.First(r => r.Verdict == "Violated").JobId;
                var pending = Assert.Single(partial, r => r.Status == "Queued").JobId;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var resume = new ManualResetEventSlim();
                var bound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var approval = Task.Run(() => store.ApprovePolicyObjectivesAsync(basis, requester.AccountId, 0, sources =>
                {
                    var selected = sources.Single(r => r.JobId == basis);
                    bound.SetResult();
                    resume.Wait(deadline.Token);
                    return new([], false, [], false, false, 0, 0, 0,
                        PolicyPlan: new(basis, [new(selected.JobId, true, false, false)], []));
                }, deadline.Token));
                try
                {
                    await bound.Task.WaitAsync(deadline.Token);
                    Assert.True(await worker.RunNextAsync(deadline.Token));
                }
                finally { resume.Set(); }
                Assert.True(await approval);
                var saved = Assert.Single(await store.ReadObjectivesAsync(basis, default));
                var frozen = saved.Specification.PolicyPlan!.Sources.Single(r => r.JobId == pending);
                Assert.Equal("Queued", frozen.Status);
                Assert.Null(frozen.EvidenceId);
                var current = (await store.ReadPolicySourcesAsync(basis, default)).Single(r => r.JobId == pending);
                Assert.Equal("Completed", current.Status);
                Assert.NotNull(current.EvidenceId);
                return saved.Revision;
            }

            async Task<string> QueuePlan()
            {
                using var accepted = await ScopeFormAsync(browser, edit, page,
                    ("objectivesId",version.Id.ToString()), ("requestKey",Guid.NewGuid().ToString()));
                Assert.Equal(HttpStatusCode.Found, accepted.StatusCode);
                return accepted.Headers.Location!.OriginalString;
            }

            async Task Reverify(Guid original)
            {
                using var posted = await ScopeFormAsync(browser, $"/organizations/{organization}/assessments/{original}/reverify",
                    page, ("requestKey",Guid.NewGuid().ToString()));
                Assert.Equal(HttpStatusCode.Found, posted.StatusCode);
                Assert.True(await worker.RunNextAsync());
            }
        });
    }

    [PostgresFact]
    public async Task WorkflowChecksShareOnlyTheirOwnRunsObservationsAndStillCheckAccess()
    {
        await WithPolicyBrowserAsync(async (_, management, path) =>
        {
            var organization = Guid.Parse(path.Split('/')[2]);
            var policy = Guid.NewGuid();
            using var settings = JsonDocument.Parse("""{"SC-11":{"permissions":"read"},"SC-12":{"allowApproval":true}}""");
            await new PolicyVersionStore(database).ApproveAsync(null, "Workflow policy", requester.AccountId,
                settings.RootElement, default, policy);
            var scopes = new AssessmentScopeStore(database);
            var connection = Assert.Single(await scopes.ListActiveConnectionsAsync(default));
            var scope = Guid.NewGuid();
            Assert.Equal(1L, await scopes.SaveAsync(scope, 0, connection, policy, "Workflow settings",
                new([9000000123], ["SC-11", "SC-12"]), requester.AccountId, default));
            var accessible = true;
            var github = new BranchGitHub("main")
            {
                BeforeRead = request =>
                {
                    var uri = request.RequestUri!.AbsolutePath;
                    var json = uri switch
                    {
                        "/repositories/9000000123" => """{"id":9000000123,"name":"example-repo","owner":{"id":7000000042,"login":"example-org"},"default_branch":"main"}""",
                        "/orgs/example-org/actions/permissions" when accessible => """{"enabled_repositories":"all"}""",
                        "/repos/example-org/example-repo/actions/permissions" => """{"enabled":true}""",
                        _ when uri.EndsWith("/permissions/workflow", StringComparison.Ordinal) =>
                            """{"default_workflow_permissions":"read","can_approve_pull_request_reviews":false}""",
                        _ => null
                    };
                    return Task.FromResult<HttpResponseMessage?>(json is not null
                        ? new(HttpStatusCode.OK) { Content = new StringContent(json) }
                        : uri == "/orgs/example-org/actions/permissions" ? new(HttpStatusCode.Forbidden) : null);
                }
            };
            using var http = new HttpClient(github);
            using var key = RSA.Create(2048);
            await using var workerDb = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { Options = $"-c role={schema}_worker" }.ConnectionString);
            var processor = new Sc02QueueProcessor(organization, new Sc02AccessStore(management),
                new Sc02AssessmentLeaseStore(workerDb), new Sc02AssessmentResultStore(workerDb),
                new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "fixture", key));
            var jobs = new Sc02AssessmentJobStore(database);
            var results = new Sc02AssessmentResultStore(database);
            for (var run = 1; run <= 2; run++)
            {
                var root = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedAsync(requester,
                    new(Guid.NewGuid(), scope, 1)));
                Assert.True(await processor.RunNextAsync());
                accessible = run == 1;
                Assert.True(await processor.RunNextAsync());
                Assert.Equal(2 * run, github.Paths.Count(uri => uri.EndsWith("/permissions/workflow", StringComparison.Ordinal)));
                var items = await results.ReadReportItemsAsync(root.JobId, default);
                Assert.Equal(2, items.Count);
                if (!accessible)
                {
                    Assert.Single(items, item => item.Verdict == "Inconclusive");
                    continue;
                }
                Assert.Equal("Satisfied", items.Single(item => item.Check == "SC-11").Verdict);
                Assert.Equal("Violated", items.Single(item => item.Check == "SC-12").Verdict);
                var saved = await new RepairPlanStore(database).ReadPolicySourcesAsync(root.JobId, default);
                var bot = saved.Single(r => r.Check == "SC-12").JobId;
                var plan = PolicyRepairPlanner.Plan(new(root.JobId, [new(bot,true,false,false)], saved));
                Assert.Equal("Unsupported", plan.Status);
                Assert.Contains(plan.Issues, i => i.Origin == bot && i.Kind == "ExternalAuthority");
                Assert.Empty(plan.Steps);
                var observations = new List<JsonElement[]>();
                foreach (var item in items)
                    observations.Add((await results.ReadAsync(item.JobId))!.Result!.Value.GetProperty("evidence")
                        .EnumerateArray().Where(row => row.GetProperty("source").GetString()!.EndsWith("WorkflowPermissions"))
                        .OrderBy(row => row.GetProperty("reference").GetString()).ToArray());
                Assert.Equal(2, observations[0].Length);
                Assert.Equal(observations[0].Select(row => row.GetProperty("collectedAt").GetDateTime()).ToArray(),
                    observations[1].Select(row => row.GetProperty("collectedAt").GetDateTime()).ToArray());
            }
        });
    }

    [PostgresFact]
    public async Task ScopeBrowserRunsSelectedChecksWithTheVersionCapturedBeforeAnEdit()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var organization = Guid.Parse(policies.Split('/')[2]);
            var scopes = $"/organizations/{organization}/scopes";
            var initial = Guid.NewGuid();
            using var firstRequirements = JsonDocument.Parse("""{"SC-01":{"requirePullRequest":true},"SC-02":{"requiredApprovals":2}}""");
            var versions = new PolicyVersionStore(database);
            Assert.Equal(initial, await versions.ApproveAsync(null, "Policy at acceptance", requester.AccountId,
                firstRequirements.RootElement, default, initial));
            await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
            var home = await browser.GetStringAsync("/");
            Assert.Contains($"href='{scopes}'", home);
            Assert.DoesNotContain("name='requestKey'", home);
            const long repository = 9000000123;
            var editor = await browser.GetStringAsync(scopes + "/new");
            using var review = await ScopeFormAsync(browser, scopes, editor, ("intent", "review"), ("name", "Scope A"),
                ("connectionId", connectionId.ToString()), ("policyVersionId", initial.ToString()),
                ("repositoryId", repository.ToString()), ("checkId", "SC-01"), ("checkId", "SC-02"));
            Assert.Equal(HttpStatusCode.OK, review.StatusCode);
            var summary = await review.Content.ReadAsStringAsync();
            Assert.Contains("Policy at acceptance", summary);
            Assert.Equal(0, await CountJobsAsync());
            using var save = await ScopeFormAsync(browser, scopes, summary, ("intent", "save"),
                ("confirmation", FormValue(summary, "confirmation")));
            Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
            var scope = save.Headers.Location!.OriginalString;
            Assert.Equal(0, await CountJobsAsync());
            var saved = await browser.GetStringAsync(scope);
            var runForm = FormValue(saved, "runRequest");
            var submissions = await Task.WhenAll(
                ScopeFormAsync(browser, scope + "/run", saved, ("runRequest", runForm)),
                ScopeFormAsync(browser, scope + "/run", saved, ("runRequest", runForm)));
            using var submitted = submissions[0];
            using var duplicate = submissions[1];
            Assert.Equal(HttpStatusCode.Redirect, submitted.StatusCode);
            Assert.Equal(submitted.Headers.Location, duplicate.Headers.Location);
            var waiting = await browser.GetStringAsync(scope);
            var run = submitted.Headers.Location!.OriginalString;
            Assert.Contains("Policy at acceptance", await browser.GetStringAsync(run));
            Assert.Equal(2, await CountJobsAsync());
            await using var jobQuery = database.CreateCommand("""
                SELECT job_id FROM work_job WHERE policy_version_id = @version AND input_snapshot #>> '{target,checkId}' = 'SC-02'
                """);
            jobQuery.Parameters.AddWithValue("version", initial);
            var job = Assert.IsType<Guid>(await jobQuery.ExecuteScalarAsync());
            var leases = new Sc02AssessmentLeaseStore(database);
            var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(job,
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
            var pinnedRemoved = false;
            var github = new BranchGitHub("main")
            {
                BeforeRead = request => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath switch
                {
                    var remote when remote == $"/repositories/{repository}" => new(HttpStatusCode.OK) { Content = new StringContent("""
                        {"id":9000000123,"name":"example-repo","owner":{"id":7000000042,"login":"example-org"},"default_branch":"main"}
                        """) },
                    "/repos/example-org/example-repo/branches/main" when pinnedRemoved => new(HttpStatusCode.NotFound),
                    _ => null
                })
            };
            using var gitHubHttp = new HttpClient(github);
            var runner = new Sc02JobRunner(new GitHubRepositoryReader(gitHubHttp));
            var prepared = Assert.IsType<Sc02JobPreparation.Ready>(await runner.PrepareLeasedJobAsync(leases, lease, "fixture-token"));
            Assert.Equal("refs/heads/main", prepared.Job.ResolvedBranchReference);
            var latest = Guid.NewGuid();
            using var laterRequirements = JsonDocument.Parse("""{"SC-02":{"requiredApprovals":5}}""");
            Assert.Equal(latest, await versions.ApproveAsync(initial, "Revised policy", requester.AccountId,
                laterRequirements.RootElement, default, latest));
            var edit = await browser.GetStringAsync(scope + "/edit");
            using var editReview = await ScopeFormAsync(browser, scope, edit, ("intent", "review"),
                ("revision", FormValue(edit, "revision")), ("name", "Scope A"), ("connectionId", connectionId.ToString()),
                ("policyVersionId", latest.ToString()), ("repositoryId", repository.ToString()), ("checkId", "SC-02"));
            Assert.Equal(HttpStatusCode.OK, editReview.StatusCode);
            var editSummary = await editReview.Content.ReadAsStringAsync();
            var editConfirmation = FormValue(editSummary, "confirmation");
            using var edited = await ScopeFormAsync(browser, scope, editSummary, ("intent", "save"), ("confirmation", editConfirmation));
            Assert.Equal(HttpStatusCode.Redirect, edited.StatusCode);
            using var oldEdit = await ScopeFormAsync(browser, scope, editSummary, ("intent", "save"), ("confirmation", editConfirmation));
            Assert.Equal(HttpStatusCode.Conflict, oldEdit.StatusCode);
            using var replay = await ScopeFormAsync(browser, scope + "/run", saved, ("runRequest", runForm));
            Assert.Equal(submitted.Headers.Location, replay.Headers.Location);
            using var unaccepted = await ScopeFormAsync(browser, scope + "/run", waiting,
                ("runRequest", FormValue(waiting, "runRequest")));
            Assert.Equal(HttpStatusCode.Conflict, unaccepted.StatusCode);
            Assert.Equal(2, await CountJobsAsync());
            var execution = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "fixture-token"));
            Assert.Equal(initial, execution.Result.PolicyVersionId);
            Assert.Equal(2, Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(execution.Result.Outcome).Judgment.RequiredApprovals);
            var reports = new Sc02AssessmentResultStore(database);
            Assert.True(await runner.PublishAsync(reports, lease, execution));
            var originalResult = (await reports.ReadAsync(job))!.Result!.Value;
            Assert.Equal(initial, originalResult.GetProperty("policyVersionId").GetGuid());
            Assert.NotEmpty(originalResult.GetProperty("evidence").EnumerateArray());
            github.DefaultBranch = "replacement";
            pinnedRemoved = true;
            using var signingKey = RSA.Create(2048);
            var processor = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), leases, reports,
                runner, new GitHubInstallationTokenIssuer(gitHubHttp, "fixture-client", signingKey));
            Assert.True(await processor.RunNextAsync());
            await using var siblingQuery = database.CreateCommand("SELECT job_id FROM work_job WHERE input_snapshot #>> '{target,checkId}' = 'SC-01'");
            var siblingId = Assert.IsType<Guid>(await siblingQuery.ExecuteScalarAsync());
            var sibling = (await reports.ReadAsync(siblingId))!.Result!.Value;
            Assert.Equal(initial, sibling.GetProperty("policyVersionId").GetGuid());
            Assert.Equal("Inconclusive", sibling.GetProperty("verdict").GetString());
            Assert.Equal("TargetUnavailable", sibling.GetProperty("reason").GetString());
            Assert.Equal("refs/heads/main", sibling.GetProperty("branch").GetString());
            Assert.DoesNotContain(github.Paths, path => path.Contains("/branches/replacement", StringComparison.Ordinal));
            var currentScope = await browser.GetStringAsync(scope);
            using var secondRun = await ScopeFormAsync(browser, scope + "/run", currentScope,
                ("runRequest", FormValue(currentScope, "runRequest")));
            Assert.Equal(HttpStatusCode.Redirect, secondRun.StatusCode);
            Assert.Contains("Revised policy", await browser.GetStringAsync(secondRun.Headers.Location!.OriginalString));
            Assert.True(JsonElement.DeepEquals(originalResult, (await reports.ReadAsync(job))!.Result!.Value));
            Assert.Equal(3, await CountJobsAsync());
        }, presetScope: false);
    }

    [PostgresFact]
    public async Task ScopeBrowserRejectsForeignPoliciesUnauthorizedRepositoriesAndReviewerActions()
    {
        await WithPolicyBrowserAsync(async (browser, management, policies) =>
        {
            var scopes = policies[..^"policies".Length] + "scopes";
            var foreignSchema = schema + "_foreign_scope";
            var foreignPolicy = Guid.NewGuid();
            await using var other = database.CreateCommand($"""
                CREATE SCHEMA {foreignSchema};
                CREATE TABLE {foreignSchema}.policy_version (LIKE policy_version INCLUDING ALL);
                INSERT INTO {foreignSchema}.policy_version (policy_version_id, policy_id, version_number, requirements)
                VALUES (@id, @id, 1, @requirements::jsonb);
                """);
            other.Parameters.AddWithValue("id", foreignPolicy);
            other.Parameters.AddWithValue("requirements", """{"SC-02":{"requiredApprovals":1}}""");
            await other.ExecuteNonQueryAsync();
            try
            {
                var editor = await browser.GetStringAsync(scopes + "/new");
                using var unbound = await ReviewAsync(foreignPolicy, 9000000123);
                Assert.Equal(HttpStatusCode.BadRequest, unbound.StatusCode);
                using var unauthorized = await ReviewAsync(policyVersionId, 9000000999);
                Assert.Equal(HttpStatusCode.BadRequest, unauthorized.StatusCode);
                await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
                using var denied = await ReviewAsync(policyVersionId, 9000000123);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Equal(0, await CountJobsAsync());
                await using var count = database.CreateCommand("SELECT count(*) FROM assessment_scope");
                Assert.Equal(1L, await count.ExecuteScalarAsync());

                Task<HttpResponseMessage> ReviewAsync(Guid version, long repository) => ScopeFormAsync(browser, scopes, editor,
                    ("intent", "review"), ("name", "Scope"), ("connectionId", connectionId.ToString()),
                    ("policyVersionId", version.ToString()), ("repositoryId", repository.ToString()), ("checkId", "SC-02"));
            }
            finally
            {
                await using var cleanup = database.CreateCommand($"DROP SCHEMA {foreignSchema} CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        });
    }

    [PostgresTheory]
    [InlineData(500)]
    [InlineData(501)]
    public async Task ScopeBrowserEnforcesRepositoryLimitAtSaveAndAdmission(int count)
    {
        await WithPolicyBrowserAsync(async (browser, _, policies) =>
        {
            var scopes = policies[..^"policies".Length] + "scopes";
            var repositoryIds = Enumerable.Range(1, count).Select(id => (long)id).ToArray();
            await using (var connection = database.CreateCommand("UPDATE github_connection SET repository_access = to_jsonb(@ids)"))
            {
                connection.Parameters.AddWithValue("ids", repositoryIds);
                await connection.ExecuteNonQueryAsync();
            }
            var editor = await browser.GetStringAsync(scopes + "/new");
            var fields = new (string Name, string Value)[]
            {
                ("intent", "review"), ("name", "Large scope"), ("connectionId", connectionId.ToString()),
                ("policyVersionId", policyVersionId.ToString()), ("checkId", "SC-02")
            };
            using var review = await ScopeFormAsync(browser, scopes, editor,
                [.. fields, .. repositoryIds.Select(repository => ("repositoryId", repository.ToString()))]);
            if (count == 501)
            {
                Assert.Equal(HttpStatusCode.BadRequest, review.StatusCode);
                Assert.Contains("500", await review.Content.ReadAsStringAsync());
                await using var previous = database.CreateCommand("""
                    UPDATE assessment_scope SET selection = jsonb_build_object('branchMode', 'Default',
                        'repositoryIds', to_jsonb(@ids), 'checkIds', jsonb_build_array('SC-02'))
                    """);
                previous.Parameters.AddWithValue("ids", repositoryIds);
                await previous.ExecuteNonQueryAsync();
                Assert.IsType<AssessmentAdmission.ScopeUnavailable>(await new Sc02AssessmentJobStore(database)
                    .AcceptAuthorizedAsync(requester, NewRequest()));
                Assert.Equal(0, await CountJobsAsync());
                return;
            }

            Assert.Equal(HttpStatusCode.OK, review.StatusCode);
            var summary = await review.Content.ReadAsStringAsync();
            using var saved = await ScopeFormAsync(browser, scopes, summary, ("intent", "save"),
                ("confirmation", FormValue(summary, "confirmation")));
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            var scope = saved.Headers.Location!.OriginalString;
            var details = await browser.GetStringAsync(scope);
            var runRequest = FormValue(details, "runRequest");
            using var wrongPurpose = await ScopeFormAsync(browser, policies, details, ("intent", "approve"),
                ("confirmation", runRequest));
            Assert.Equal(HttpStatusCode.BadRequest, wrongPurpose.StatusCode);
            using var run = await ScopeFormAsync(browser, scope + "/run", details, ("runRequest", runRequest));
            Assert.Equal(HttpStatusCode.Redirect, run.StatusCode);
            Assert.Equal(500, await CountJobsAsync());
        });
    }

    private static async Task<HttpResponseMessage> ScopeFormAsync(HttpClient browser, string path, string page,
        params (string Name, string Value)[] fields)
    {
        using var content = new FormUrlEncodedContent(fields.Select(field => KeyValuePair.Create(field.Name, field.Value))
            .Append(KeyValuePair.Create("__RequestVerificationToken", FormValue(page, "__RequestVerificationToken"))));
        return await browser.PostAsync(path, content);
    }

    [PostgresFact]
    public async Task OrganizationBrowserCreatesOnePendingOrganizationAndFirstAdmin()
    {
        await WithPolicyBrowserAsync(async (browser, management, _) =>
        {
            var editor = await browser.GetStringAsync("/organizations/new");
            var key = FormValue(editor, "requestKey");
            using var created = await ScopeFormAsync(browser, "/organizations", editor,
                ("name", "New workspace"), ("requestKey", key));
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
            var url = created.Headers.Location!.OriginalString;
            using var replay = await ScopeFormAsync(browser, "/organizations", editor,
                ("name", "New workspace"), ("requestKey", key));
            Assert.Equal(created.Headers.Location, replay.Headers.Location);
            Assert.Contains("New workspace", await browser.GetStringAsync(url));
            Assert.Contains(url, await browser.GetStringAsync("/organizations"));

            await using var query = management.CreateCommand("""
                SELECT m.account_id, m.role, d.status FROM organization o
                JOIN membership m ON m.organization_id = o.organization_id
                JOIN organization_directory d ON d.organization_id = o.organization_id
                WHERE o.name = 'New workspace'
                """);
            await using var row = await query.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal(requester.AccountId, row.GetGuid(0));
            Assert.Equal("Admin", row.GetString(1));
            Assert.Equal("Pending", row.GetString(2));
            Assert.False(await row.ReadAsync());
        });
    }

    [PostgresFact]
    public async Task FirstGitHubSignInKeepsOneAccountWithoutCreatingMembership()
    {
        await using var management = await SetupManagementAsync(Guid.NewGuid());
        var access = new Sc02AccessStore(management);
        var sessions = await Task.WhenAll(access.StartSessionAsync(978, default), access.StartSessionAsync(978, default));
        var first = Assert.IsType<(Guid AccountId, Guid SessionId)>(sessions[0]);
        var second = Assert.IsType<(Guid AccountId, Guid SessionId)>(sessions[1]);
        Assert.Equal(first.AccountId, second.AccountId);
        Assert.NotEqual(first.SessionId, second.SessionId);
        await using var count = management.CreateCommand("SELECT count(*) FROM membership WHERE account_id = @account");
        count.Parameters.AddWithValue("account", first.AccountId);
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task InvitationsAreBoundToTheGitHubAccountAndMembershipKeepsAnActiveAdmin()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        await ChangeRoleAsync(management, requester.MembershipId, "Admin");
        var store = new OrganizationStore(management);
        var id = Assert.IsType<Guid>(await store.InviteAsync(organization, requester.AccountId, 978, "invitee", "Evaluator", default));
        Assert.Null(await store.ReadInvitationForAccountAsync(id, requester.AccountId, default));
        Assert.Null(await store.AcceptInvitationAsync(id, requester.AccountId, default));
        var access = new Sc02AccessStore(management);
        var account = (await access.StartSessionAsync(978, default))!.Value.AccountId;
        Assert.Equal(organization, await store.AcceptInvitationAsync(id, account, default));
        Assert.Null(await store.AcceptInvitationAsync(id, account, default));
        var member = (await access.GetMembershipAsync(organization, account, default))!;
        Assert.False(await store.UpdateMemberAsync(organization, account, requester.MembershipId, 1, "Reviewer", "Active", default));
        var admin = (await access.GetMembershipAsync(organization, requester.AccountId, default))!;
        Assert.False(await store.UpdateMemberAsync(organization, requester.AccountId, admin.Requester.MembershipId,
            admin.Requester.AuthorizationVersion, "Reviewer", "Active", default));
        Assert.True(await store.UpdateMemberAsync(organization, requester.AccountId, member.Requester.MembershipId,
            member.Requester.AuthorizationVersion, "Reviewer", "Active", default));
        Assert.NotNull(await access.FindPendingRevocationAsync(organization, default));
        Assert.Equal("Reviewer", (await access.GetMembershipAsync(organization, account, default))!.Role);
    }

    [ProvisioningFact]
    public async Task ProvisionerCreatesTwoIndependentDatabasesAndGrantsOnlyTheMatchingCredentials()
    {
        await using var management = await SetupManagementAsync(Guid.NewGuid());
        var store = new OrganizationStore(management);
        var first = (await store.CreateAsync(requester.AccountId, Guid.NewGuid(), "First tenant", 3, 4, default))!.Value;
        var second = (await store.CreateAsync(requester.AccountId, Guid.NewGuid(), "Second tenant", 3, 4, default))!.Value;
        var web = Directory.CreateTempSubdirectory("vanta-web-");
        var worker = Directory.CreateTempSubdirectory("vanta-worker-");
        var webRole = schema + "_mw";
        var workerRole = schema + "_mk";
        var provisionerRole = schema + "_mp";
        var clusterSettings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable)!) { Pooling = false };
        try
        {
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await using (var grant = management.CreateCommand($"""
                CREATE ROLE {webRole} LOGIN PASSWORD '{password}';
                CREATE ROLE {workerRole} LOGIN PASSWORD '{password}';
                CREATE ROLE {provisionerRole} LOGIN PASSWORD '{password}';
                CALL grant_management_runtime('{webRole}', '{workerRole}', '{provisionerRole}');
                """))
                await grant.ExecuteNonQueryAsync();

            await using var webManagement = ConnectAs(webRole);
            await using var workerManagement = ConnectAs(workerRole);
            await using var provisioningManagement = ConnectAs(provisionerRole);
            var provisioner = new OrganizationProvisioner(provisioningManagement, clusterSettings.ConnectionString,
                web.FullName, worker.FullName, development: true, pendingJobLimit: 2);
            Assert.True(await provisioner.RunNextAsync(default));
            Assert.True(await provisioner.RunNextAsync(default));
            var a = (await store.ReadAsync(first, default))!;
            var b = (await store.ReadAsync(second, default))!;
            Assert.True(a.Status == "Ready" && b.Status == "Ready", $"Provisioning states: {a.Status}, {b.Status}.");
            var access = new Sc02AccessStore(management);
            await using var webDatabase = Assert.IsAssignableFrom<NpgsqlDataSource>(await new TenantDirectory(store, access, web.FullName, development: true).OpenAsync(first, worker: false, default));
            await using var databaseIdentity = webDatabase.CreateCommand("SELECT organization_id FROM tenant_identity");
            Assert.Equal(first, await databaseIdentity.ExecuteScalarAsync());

            var workerStore = new OrganizationStore(workerManagement);
            Assert.Contains(first, await workerStore.ReadReadyIdsAsync(default));
            await using var workerDatabase = Assert.IsAssignableFrom<NpgsqlDataSource>(
                await new TenantDirectory(workerStore, new Sc02AccessStore(workerManagement), worker.FullName, development: true)
                    .OpenAsync(first, worker: true, default));
            await using var workerIdentity = workerDatabase.CreateCommand("SELECT organization_id FROM tenant_identity");
            Assert.Equal(first, await workerIdentity.ExecuteScalarAsync());

            var original = await File.ReadAllTextAsync(Path.Combine(web.FullName, a.WebCredential!));
            var wrong = new NpgsqlConnectionStringBuilder(original) { Database = b.Database, Pooling = false };
            await using var wrongConnection = new NpgsqlConnection(wrong.ConnectionString);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => wrongConnection.OpenAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);

            var oauth = new LoginGitHub();
            using var backchannel = new HttpClient(oauth);
            await using var app = BuildBrowserApp(first, null, management, backchannel, settings:
                ["--Vanta:OrganizationId=", $"--Vanta:TenantCredentialsDirectory={web.FullName}",
                    $"--ConnectionStrings:Management={RoleConnectionString(webRole)}"]);
            await app.StartAsync();
            using var browser = MakeBrowser(new Uri(app.Urls.Single()));
            await SignInAsync(browser, oauth);
            var write = $"/organizations/{first}/policies";
            var list = $"/organizations/{second}/policies";
            var editor = await browser.GetStringAsync(write + "/new");
            using var review = await ReviewPolicyAsync(browser, write, FormValue(editor, "__RequestVerificationToken"), "First tenant policy", "2");
            Assert.Equal(HttpStatusCode.OK, review.StatusCode);
            using var saved = await ApprovePolicyAsync(browser, write, await review.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Contains("First tenant policy", await browser.GetStringAsync(write));
            Assert.DoesNotContain("First tenant policy", await browser.GetStringAsync(list));
            using var foreign = await browser.GetAsync(list + "/" + saved.Headers.Location!.OriginalString.Split('/')[^1]);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

            var webStore = new OrganizationStore(webManagement);
            var webAccess = new Sc02AccessStore(webManagement);
            var signIn = (await webAccess.StartSessionAsync(978, default))!.Value;
            var invitation = (await webStore.InviteAsync(first, requester.AccountId, 978, "member", "Evaluator", default))!.Value;
            Assert.Equal(first, await webStore.AcceptInvitationAsync(invitation, signIn.AccountId, default));
            var seat = (await webAccess.GetMembershipAsync(first, signIn.AccountId, default))!.Requester;
            Assert.True(await webStore.UpdateMemberAsync(first, requester.AccountId, seat.MembershipId,
                seat.AuthorizationVersion, "Reviewer", "Active", default));
            var workerAccess = new Sc02AccessStore(workerManagement);
            var revocation = Assert.IsType<AssessmentRevocation>(await workerAccess.FindPendingRevocationAsync(first, default));
            await workerAccess.MarkRevocationAppliedAsync(first, revocation.Id, default);
            Assert.Null(await workerAccess.FindPendingRevocationAsync(first, default));

            await using (var link = management.CreateCommand($"""
                INSERT INTO github_link_registry (github_organization_id, organization_id, connection_id, status)
                VALUES (7000000999, '{first:D}', gen_random_uuid(), 'Disconnecting');
                """))
                await link.ExecuteNonQueryAsync();
            var links = new GitHubLinkStore(workerManagement);
            var pending = Assert.IsType<GitHubLink>(await links.FindSettlementAsync(first, default));
            Assert.True(await links.SettleAsync(pending, saved: true, default));
            Assert.Null(await links.FindSettlementAsync(first, default));

            foreach (var statement in new[]
            {
                "UPDATE membership SET status = 'Disabled' WHERE false",
                "DELETE FROM github_link_registry WHERE false",
                "DELETE FROM management_recovery_generation WHERE false"
            })
            {
                await using var forbidden = workerManagement.CreateCommand(statement);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(() => forbidden.ExecuteNonQueryAsync())).SqlState);
            }

            NpgsqlDataSource ConnectAs(string role) => NpgsqlDataSource.Create(RoleConnectionString(role));
            string RoleConnectionString(string role) => new NpgsqlConnectionStringBuilder(management.ConnectionString)
            {
                Username = role, Password = password, Pooling = false
            }.ConnectionString;
        }
        finally
        {
            foreach (var role in new[] { webRole, workerRole, provisionerRole })
            {
                await using var revoke = management.CreateCommand($"""
                    DO $$ BEGIN
                        IF EXISTS (SELECT FROM pg_roles WHERE rolname = '{role}') THEN
                            DROP OWNED BY {role};
                            DROP ROLE {role};
                        END IF;
                    END $$;
                    """);
                await revoke.ExecuteNonQueryAsync();
            }
            await using var cluster = new NpgsqlConnection(clusterSettings.ConnectionString);
            await cluster.OpenAsync();
            foreach (var id in new[] { first, second })
            {
                var prefix = "vanta_" + id.ToString("N");
                await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {prefix} WITH (FORCE)", cluster))
                    await drop.ExecuteNonQueryAsync();
                await using var roles = new NpgsqlCommand($"DROP ROLE IF EXISTS {prefix}_web, {prefix}_worker", cluster);
                await roles.ExecuteNonQueryAsync();
            }
            web.Delete(true);
            worker.Delete(true);
        }
    }

    [PostgresFact]
    public async Task GitHubLinkBrowserVerifiesOwnerShowsPagedInventoryAndCancelsOnlyRevokedJobs()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        await ChangeRoleAsync(management, requester.MembershipId, "Admin");
        using var rsa = RSA.Create(2048);
        var secretDir = Directory.CreateTempSubdirectory("vanta-link-test-");
        var keyFile = Path.Combine(secretDir.FullName, "fixture.pem");
        try
        {
            await File.WriteAllTextAsync(keyFile, rsa.ExportPkcs8PrivateKeyPem());
            var login = new LoginGitHub();
            var linkAuth = new LoginGitHub();
            using var loginHttp = new HttpClient(login);
            using var linkHttp = new HttpClient(linkAuth);
            await using var app = BuildBrowserApp(organization, scopeId, management, loginHttp,
                settings: ["--GitHubApp:ApplicationId=42", "--GitHubApp:ClientId=fixture-link", "--GitHubApp:ClientSecret=fixture-secret",
                    $"--GitHubApp:PrivateKeyPath={keyFile}"]);
            app.Services.GetRequiredService<IOptionsMonitor<OAuthOptions>>().Get("GitHubAppLink").Backchannel = linkHttp;
            var fake = new DirectoryGitHub();
            app.Services.GetRequiredService<IOptionsMonitor<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
                .Get(nameof(GitHubDirectory)).HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = fake);
            await app.StartAsync();
            using var browser = MakeBrowser(new Uri(app.Urls.Single()));
            await SignInAsync(browser, login);
            var path = $"/organizations/{organization}/connections";
            var memberPicker = await VerifyAsync();
            Assert.DoesNotContain("example-new-org", await browser.GetStringAsync(memberPicker));
            fake.Owner = true;
            var picker = await VerifyAsync();
            var inventory = await browser.GetStringAsync(picker);
            Assert.Contains("alpha-repository", inventory);
            Assert.Contains("second-default", inventory);
            using var invalid = await ScopeFormAsync(browser, picker, inventory, ("installationId", "789"), ("repositoryId", "999"));
            Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);
            using var accepted = await ScopeFormAsync(browser, picker, inventory, ("installationId", "789"),
                ("repositoryId", "41"), ("repositoryId", "42"));
            Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
            var url = accepted.Headers.Location!.OriginalString;
            var id = Guid.Parse(url.Split('/')[^1]);
            var oldJob = await QueueAsync(41);
            var secondJob = await QueueAsync(42);
            var page = await browser.GetStringAsync(url);
            Assert.Contains("alpha-repository", page);
            fake.Partial = true;
            using var incomplete = await ScopeFormAsync(browser, url + "/refresh", page);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, incomplete.StatusCode);
            Assert.Equal("Queued", (await new Sc02AssessmentResultStore(database).ReadAsync(oldJob))!.Status);
            fake.Partial = false;
            using var refreshed = await ScopeFormAsync(browser, url + "/refresh", page);
            Assert.Equal(HttpStatusCode.Redirect, refreshed.StatusCode);
            var results = new Sc02AssessmentResultStore(database);
            Assert.Equal(new Sc02JobDetails("Cancelled", null, "RepositoryAccessRevoked"), await results.ReadAsync(oldJob));
            Assert.Equal("Queued", (await results.ReadAsync(secondJob))!.Status);
            fake.Installation = 790;
            var reauthorizationPicker = await VerifyAsync();
            var reauthorization = await browser.GetStringAsync(reauthorizationPicker);
            using var relinked = await ScopeFormAsync(browser, reauthorizationPicker, reauthorization,
                ("installationId", "790"), ("repositoryId", "42"));
            Assert.Equal(accepted.Headers.Location, relinked.Headers.Location);
            Assert.Equal(new Sc02JobDetails("Cancelled", null, "RepositoryAccessRevoked"), await results.ReadAsync(secondJob));
            var replacementJob = await QueueAsync(42);
            using var disconnected = await ScopeFormAsync(browser, url + "/disconnect", page);
            Assert.Equal(HttpStatusCode.Redirect, disconnected.StatusCode);
            Assert.Equal(new Sc02JobDetails("Cancelled", null, "ConnectionDisconnected"), await results.ReadAsync(replacementJob));
            Assert.Null(await new GitHubLinkStore(management).ReadLinkAsync(organization, id, default));
            Assert.Equal("Disabled", (await new TenantGitHubConnections(database, new GitHubLinkStore(management)).ReadAsync(id, default))!.Status);

            async Task<string> VerifyAsync()
            {
                var form = await browser.GetStringAsync(path);
                using var challenge = await ScopeFormAsync(browser, path + "/authorize", form);
                Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
                var query = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
                linkAuth.Challenge = query["code_challenge"].ToString();
                using var callback = await browser.GetAsync(QueryHelpers.AddQueryString("/github-app/callback", new Dictionary<string, string?>
                    { ["state"] = query["state"].ToString(), ["code"] = "test-code" }));
                Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
                return callback.Headers.Location!.OriginalString;
            }

            async Task<Guid> QueueAsync(long repository)
            {
                var newScope = Guid.NewGuid();
                await using var create = database.CreateCommand("""
                    INSERT INTO assessment_scope (scope_id, connection_id, policy_version_id, name, selection)
                    VALUES (@scope, @connection, @policy, 'Linked scope', jsonb_build_object('branchMode', 'Default',
                        'repositoryIds', jsonb_build_array(@repo), 'checkIds', jsonb_build_array('SC-02')))
                    """);
                create.Parameters.AddWithValue("scope", newScope);
                create.Parameters.AddWithValue("connection", id);
                create.Parameters.AddWithValue("policy", policyVersionId);
                create.Parameters.AddWithValue("repo", repository);
                await create.ExecuteNonQueryAsync();
                return await AcceptJobAsync(new Sc02AssessmentJobStore(database), new(Guid.NewGuid(), newScope, 1));
            }
        }
        finally { secretDir.Delete(true); }
    }

    [PostgresFact]
    public async Task GitHubReservationsExcludeAnotherOrganizationAndRecoverAnInterruptedActivation()
    {
        var first = Guid.NewGuid();
        await using var management = await SetupManagementAsync(first);
        await ChangeRoleAsync(management, requester.MembershipId, "Admin");
        var other = (await new OrganizationStore(management).CreateAsync(requester.AccountId, Guid.NewGuid(), "Other", 2, 2, default))!.Value;
        var links = new GitHubLinkStore(management);
        var one = await BeginAsync(first);
        var two = await BeginAsync(other);
        const long owner = 7000000043;
        var reservations = await Task.WhenAll(links.ReserveAsync(one, owner, default), links.ReserveAsync(two, owner, default));
        Assert.Equal(1, reservations.Count(status => status == "Reserved"));
        Assert.Single(reservations, status => status is null);
        var winner = reservations[0] is not null ? one : two;
        await ExpireAsync(winner.Id);
        var abandoned = Assert.IsType<GitHubLink>(await links.FindSettlementAsync(winner.OrganizationId, default));
        Assert.False(await links.SettleAsync(abandoned with { OwnerId = owner + 1 }, saved: false, default));
        Assert.True(await links.SettleAsync(abandoned, saved: false, default));

        var interrupted = await BeginAsync(first);
        Assert.Equal("Reserved", await links.ReserveAsync(interrupted, owner, default));
        await using (var saved = database.CreateCommand("""
            INSERT INTO github_connection (connection_id, github_organization_id, installation_id, status, repository_access)
            VALUES (@id, 7000000043, 988, 'Active', '[42]')
            """))
        {
            saved.Parameters.AddWithValue("id", interrupted.Id);
            await saved.ExecuteNonQueryAsync();
        }
        var access = new Sc02AccessStore(management);
        Assert.False(await access.IsLinkedAsync(first, interrupted.Id, owner, default));
        await ExpireAsync(interrupted.Id);
        var restart = Assert.IsType<GitHubLink>(await links.FindSettlementAsync(first, default));
        Assert.True(await new TenantGitHubConnections(database, links).SettleAsync(restart, default));
        Assert.True(await access.IsLinkedAsync(first, interrupted.Id, owner, default));
        await using var audit = management.CreateCommand("SELECT count(*) FROM management_audit_event WHERE action = 'connect_github'");
        Assert.Equal(1L, await audit.ExecuteScalarAsync());

        async Task<GitHubLinkAttempt> BeginAsync(Guid organization)
        {
            var id = (await links.BeginAsync(organization, requester.AccountId, default))!.Value;
            Assert.True(await links.CompleteAttemptAsync(id, organization, requester.AccountId, JsonSerializer.SerializeToElement(Array.Empty<object>()), default));
            return (await links.ReadAttemptAsync(id, organization, requester.AccountId, default))!;
        }

        async Task ExpireAsync(Guid id)
        {
            await using var advance = management.CreateCommand("UPDATE github_link_registry SET reservation_expires_at = clock_timestamp() WHERE connection_id = @id");
            advance.Parameters.AddWithValue("id", id);
            await advance.ExecuteNonQueryAsync();
        }
    }

    private sealed class DirectoryGitHub : HttpMessageHandler
    {
        public bool Owner { get; set; }
        public bool Partial { get; set; }
        public long Installation { get; set; } = 789;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            var route = request.RequestUri.PathAndQuery;
            var json = route switch
            {
                "/users/example" => """{"id":81,"login":"example"}""",
                "/user" => """{"id":101,"login":"test-admin"}""",
                "/user/installations?per_page=100" => """{"total_count":1,"installations":[{"id":789,"app_id":42,"account":{"id":7000000043,"login":"example-new-org","type":"Organization"}}]}""".Replace("789", Installation.ToString(), StringComparison.Ordinal),
                "/orgs/example-new-org/memberships/test-admin" => Owner ? """{"role":"admin","state":"active","user":{"id":101}}"""
                    : """{"role":"member","state":"active","user":{"id":101}}""",
                var path when path == $"/user/installations/{Installation}/repositories?per_page=100" => """{"total_count":2,"repositories":[{"id":41,"name":"alpha-repository","owner":{"id":7000000043},"default_branch":"main"}]}""",
                var path when path == $"/user/installations/{Installation}/repositories?per_page=100&page=2" => """{"total_count":2,"repositories":[{"id":42,"name":"beta-repository","owner":{"id":7000000043},"default_branch":"second-default"}]}""",
                "/app/installations/789" => """{"id":789,"app_id":42,"account":{"id":7000000043,"login":"example-new-org","type":"Organization"}}""",
                "/app/installations/789/access_tokens" when request.Method == HttpMethod.Post => """{"token":"fixture-installation"}""",
                "/installation/repositories?per_page=100" when Partial => """{"total_count":2,"repositories":[{"id":42,"name":"beta-repository","owner":{"id":7000000043},"default_branch":"second-default"}]}""",
                "/installation/repositories?per_page=100" => """{"total_count":1,"repositories":[{"id":42,"name":"beta-repository","owner":{"id":7000000043},"default_branch":"second-default"}]}""",
                _ => throw new InvalidOperationException(route)
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            if (route == $"/user/installations/{Installation}/repositories?per_page=100")
                response.Headers.TryAddWithoutValidation("Link", $"<https://api.github.com/user/installations/{Installation}/repositories?per_page=100&page=2>; rel=\"next\"");
            if (route == "/user" || route.StartsWith("/user/", StringComparison.Ordinal) || route.StartsWith("/orgs/", StringComparison.Ordinal))
                Assert.Equal("test-user-token", request.Headers.Authorization?.Parameter);
            else if (route.StartsWith("/installation/repositories", StringComparison.Ordinal))
                Assert.Equal("fixture-installation", request.Headers.Authorization?.Parameter);
            return Task.FromResult(response);
        }
    }

    private sealed class ProvisioningFactAttribute : FactAttribute
    {
        public ProvisioningFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("VANTA_POSTGRES_PROVISION_TEST") != "1"
                || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable)))
                Skip = "Provisioning requires an isolated PostgreSQL instance authorized for CREATE DATABASE and CREATE ROLE.";
        }
    }

    private async Task WithPolicyBrowserAsync(Func<HttpClient, NpgsqlDataSource, string, Task> test, bool presetScope = true)
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        await ChangeRoleAsync(management, requester.MembershipId, "Admin");
        var webRole = schema + "_web";
        var workerRole = schema + "_worker";
        try
        {
            await using (var grant = database.CreateCommand($"""
                CREATE ROLE {webRole} NOLOGIN;
                CREATE ROLE {workerRole} NOLOGIN;
                CALL grant_sc02_runtime('{webRole}', '{workerRole}');
                """))
                await grant.ExecuteNonQueryAsync();
            await using var web = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
            {
                Options = $"-c role={webRole}"
            }.ConnectionString);
            var oauth = new LoginGitHub();
            using var backchannel = new HttpClient(oauth);
            await using var app = BuildBrowserApp(organization, presetScope ? scopeId : null, management, backchannel, web);
            await app.StartAsync();
            using var browser = MakeBrowser(new Uri(app.Urls.Single()));
            await SignInAsync(browser, oauth);
            await test(browser, management, $"/organizations/{organization}/policies");
        }
        finally
        {
            await using var revoke = database.CreateCommand($"""
                DROP OWNED BY {webRole}, {workerRole};
                DROP ROLE {webRole}, {workerRole};
                """);
            await revoke.ExecuteNonQueryAsync();
        }
    }

    private static async Task<HttpResponseMessage> ReviewPolicyAsync(HttpClient browser, string path, string? csrf,
        string name, string approvals)
    {
        var fields = new Dictionary<string, string>
        {
            ["name"] = name, ["requiredApprovals"] = approvals, ["intent"] = "review",
            ["requirePullRequest"] = "true", ["blockForcePush"] = "true", ["checkBypass"] = "true"
        };
        if (csrf is not null)
            fields.Add("__RequestVerificationToken", csrf);
        using var content = new FormUrlEncodedContent(fields);
        return await browser.PostAsync(path, content);
    }

    private static async Task<HttpResponseMessage> ApprovePolicyAsync(HttpClient browser, string path, string confirmation)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["intent"] = "approve",
            ["confirmation"] = FormValue(confirmation, "confirmation"),
            ["__RequestVerificationToken"] = FormValue(confirmation, "__RequestVerificationToken")
        });
        return await browser.PostAsync(path, content);
    }

    [PostgresFact]
    public async Task LostReceiptCanBeRecoveredAfterSessionExpiryByTheOriginalAccount()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var committed = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oauth = new LoginGitHub();
        using var backchannel = new HttpClient(oauth);
        await using var app = BuildBrowserApp(organization, scopeId, management, backchannel);
        app.Use(async (context, next) =>
        {
            await next(context);
            if (context.Request.Method == "POST" && context.Request.Path == "/assessments"
                && context.Response.StatusCode == 302 && !committed.Task.IsCompleted)
            {
                // The response headers have been prepared only after the real job transaction committed.
                var location = new Uri(context.Response.Headers.Location.ToString(), UriKind.Relative);
                context.Abort();
                committed.TrySetResult(location);
            }
        });
        await app.StartAsync();
        var address = new Uri(app.Urls.Single());
        using var original = MakeBrowser(address);
        await SignInAsync(original, oauth);
        var form = await original.GetStringAsync("/");
        var requestKey = FormValue(form, "requestKey");
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => PostAssessmentAsync(original, requestKey,
            FormValue(form, "__RequestVerificationToken")));
        var location = await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1L, await CountJobsAsync());

        await using var expire = management.CreateCommand("""
            UPDATE session SET last_activity_at = clock_timestamp() - interval '31 minutes';
            INSERT INTO membership (membership_id, organization_id, account_id, role, status)
            SELECT gen_random_uuid(), @org, account_id, 'Evaluator', 'Active' FROM account WHERE github_user_id = 102;
            """);
        expire.Parameters.AddWithValue("org", organization);
        await expire.ExecuteNonQueryAsync();
        Assert.DoesNotContain("name='requestKey'", await original.GetStringAsync("/"));

        oauth.UserId = 102;
        using var differentAccount = MakeBrowser(address);
        await SignInAsync(differentAccount, oauth);
        var differentForm = await differentAccount.GetStringAsync("/");
        using var denied = await PostAssessmentAsync(differentAccount, requestKey,
            FormValue(differentForm, "__RequestVerificationToken"));
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);

        oauth.UserId = 101;
        using var recovered = MakeBrowser(address);
        await SignInAsync(recovered, oauth);
        var resumed = await recovered.GetStringAsync("/");
        Assert.Equal(requestKey, FormValue(resumed, "requestKey"));
        using var accepted = await PostAssessmentAsync(recovered, requestKey, FormValue(resumed, "__RequestVerificationToken"));
        Assert.Equal(location, accepted.Headers.Location);
        Assert.Equal(1L, await CountJobsAsync());

        await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
        using var reviewer = MakeBrowser(address);
        await SignInAsync(reviewer, oauth);
        var recoveryPage = await reviewer.GetStringAsync("/");
        Assert.Contains(location.OriginalString, recoveryPage);
        Assert.DoesNotContain("action='/assessments'", recoveryPage);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradingSessionDraftsPreservesTheOriginalKeysForRecovery(bool oldMigrationAlreadyApplied)
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization, "004");
        var accepted = NewRequest();
        var uncertain = NewRequest();
        var latest = NewRequest();
        var acceptedId = await AcceptJobAsync(new Sc02AssessmentJobStore(database), accepted);
        foreach (var (draft, minutesAgo) in new[] { (accepted, 9), (uncertain, 7), (latest, 4) })
        {
            await using var seed = management.CreateCommand("""
                WITH owner_session AS (
                    INSERT INTO session (session_id, account_id, last_activity_at)
                    VALUES (gen_random_uuid(), @account, clock_timestamp() - make_interval(mins => @minutes))
                    RETURNING session_id
                )
                INSERT INTO assessment_draft (session_id, organization_id, request_key, scope_id, scope_revision)
                SELECT session_id, @org, @key, @scope, 1 FROM owner_session
                """);
            seed.Parameters.AddWithValue("account", requester.AccountId);
            seed.Parameters.AddWithValue("minutes", minutesAgo);
            seed.Parameters.AddWithValue("org", organization);
            seed.Parameters.AddWithValue("key", draft.RequestKey);
            seed.Parameters.AddWithValue("scope", scopeId);
            await seed.ExecuteNonQueryAsync();
        }
        foreach (var migration in ManagementMigrations().Where(m => string.CompareOrdinal(Path.GetFileName(m)[..3], "005") >= 0))
        {
            await using var apply = management.CreateCommand(await File.ReadAllTextAsync(migration));
            await apply.ExecuteNonQueryAsync();
            if (oldMigrationAlreadyApplied && Path.GetFileName(migration).StartsWith("005", StringComparison.Ordinal))
            {
                // The previously applied 005 kept the same keys but never recorded why a draft became inactive.
                await using var oldShape = management.CreateCommand("ALTER TABLE assessment_draft DROP COLUMN migration_recoverable");
                await oldShape.ExecuteNonQueryAsync();
            }
        }

        var oauth = new LoginGitHub();
        using var backchannel = new HttpClient(oauth);
        await using var app = BuildBrowserApp(organization, scopeId, management, backchannel);
        await app.StartAsync();
        using var browser = MakeBrowser(new Uri(app.Urls.Single()));
        await SignInAsync(browser, oauth);
        var page = await browser.GetStringAsync("/");
        Assert.Contains("href='/assessments/recovery'", page);
        Assert.Equal(latest.RequestKey.ToString(), FormValue(page, "requestKey"));
        var history = await browser.GetStringAsync("/assessments/recovery");
        Assert.Contains($"/organizations/{organization}/assessments/{acceptedId}", history);
        var csrf = FormValue(page, "__RequestVerificationToken");
        using var recovered = await PostAssessmentAsync(browser, uncertain.RequestKey.ToString(), csrf);
        if (oldMigrationAlreadyApplied)
        {
            Assert.DoesNotContain(uncertain.RequestKey.ToString(), history);
            Assert.Equal(HttpStatusCode.Conflict, recovered.StatusCode);
            Assert.Equal(1L, await CountJobsAsync());
            return;
        }

        Assert.Contains(uncertain.RequestKey.ToString(), history);
        Assert.Equal(HttpStatusCode.Redirect, recovered.StatusCode);
        using var replay = await PostAssessmentAsync(browser, uncertain.RequestKey.ToString(), csrf);
        Assert.Equal(recovered.Headers.Location, replay.Headers.Location);
        Assert.Equal(2L, await CountJobsAsync());
    }

    [PostgresFact]
    public async Task DurableRevocationClearsTheQueueHeadAndKeepsStillAuthorizedWork()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var other = new AssessmentRequester(Guid.NewGuid(), Guid.NewGuid(), 1);
        await using (var seed = management.CreateCommand("""
            INSERT INTO account VALUES (@account, 103);
            INSERT INTO membership VALUES (@membership, @organization, @account, 'Admin', 'Active', 1);
            """))
        {
            seed.Parameters.AddWithValue("account", other.AccountId);
            seed.Parameters.AddWithValue("membership", other.MembershipId);
            seed.Parameters.AddWithValue("organization", organization);
            await seed.ExecuteNonQueryAsync();
        }

        var admission = new Sc02AssessmentJobStore(database);
        var first = await AcceptJobAsync(admission, NewRequest());
        var second = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(other, NewRequest()));
        await using (var arrange = database.CreateCommand("UPDATE work_job SET accepted_at = accepted_at - interval '1 minute' WHERE job_id = @job"))
        {
            arrange.Parameters.AddWithValue("job", first);
            await arrange.ExecuteNonQueryAsync();
        }
        await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
        await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
        await ChangeRoleAsync(management, other.MembershipId, "Evaluator");

        using var key = RSA.Create(2048);
        using var http = new HttpClient(new BranchGitHub("main"));
        var results = new Sc02AssessmentResultStore(database);
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "test-id", key));

        Assert.True(await worker.RunNextAsync());
        Assert.Equal(new Sc02JobDetails("Cancelled", null, "AuthorizationRevoked"), await results.ReadAsync(first));
        Assert.Equal("Completed", (await results.ReadAsync(second.JobId))?.Status);

        await using var applied = management.CreateCommand("SELECT count(*) FROM revocation_request WHERE applied_at IS NOT NULL");
        Assert.Equal(1L, await applied.ExecuteScalarAsync());
        var late = await AcceptJobAsync(admission, NewRequest());
        await worker.RunNextAsync();
        Assert.Equal(new Sc02JobDetails("Cancelled", null, "AuthorizationRevoked"), await results.ReadAsync(late));
    }

    [PostgresFact]
    public async Task RevocationCancelsRunningWorkAndPreservesPreviouslyPublishedEvidence()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var leases = new Sc02AssessmentLeaseStore(database);
        var results = new Sc02AssessmentResultStore(database);
        using var key = RSA.Create(2048);
        using var http = new HttpClient(new BranchGitHub("main"));
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(http));
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), leases, results, runner,
            new GitHubInstallationTokenIssuer(http, "test-id", key));

        var published = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
        Assert.True(await worker.RunNextAsync());
        var running = await ClaimJobAsync(leases);
        var collected = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, running, "test-token"));

        await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
        Assert.True(await worker.RunNextAsync());

        Assert.False(await runner.PublishAsync(results, running, collected));
        Assert.Equal(new Sc02JobDetails("Cancelled", null, "AuthorizationRevoked"), await results.ReadAsync(running.JobId));
        Assert.NotNull((await results.ReadAsync(published))?.Result);
        await using var attempt = database.CreateCommand("SELECT status FROM job_attempt WHERE job_id = @job");
        attempt.Parameters.AddWithValue("job", running.JobId);
        Assert.Equal("Cancelled", await attempt.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task LocalCommitOrderDecidesTheRaceAfterTheLastSuccessfulAuthorityCheck()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var access = new Sc02AccessStore(management);
        var leases = new Sc02AssessmentLeaseStore(database);
        using var github = new HttpClient(new BranchGitHub("main"));
        var runner = new Sc02JobRunner(new GitHubRepositoryReader(github));
        var publisherName = schema + "_publish";
        var cancellerName = schema + "_cancel";
        await using var publisher = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
            { ApplicationName = publisherName }.ConnectionString);
        await using var canceller = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
            { ApplicationName = cancellerName }.ConnectionString);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        foreach (var publishFirst in new[] { true, false })
        {
            var member = (await access.GetMembershipAsync(organization, requester.AccountId, deadline.Token))!.Requester;
            var admission = new Sc02AssessmentJobStore(database);
            var accepted = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(member, NewRequest()));
            var job = Assert.IsType<QueuedAssessmentJob>(await leases.FindNextQueuedAsync());
            var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(accepted.JobId,
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
            var run = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "lab-token", deadline.Token));
            Assert.True(await access.HasAssessmentAuthorityAsync(organization, job, deadline.Token));
            await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
            var revocation = Assert.IsType<AssessmentRevocation>(await access.FindPendingRevocationAsync(organization, deadline.Token));

            await using var connection = await database.OpenConnectionAsync(deadline.Token);
            await using var transaction = await connection.BeginTransactionAsync(deadline.Token);
            await using var gate = new NpgsqlCommand("SELECT job_id FROM work_job WHERE job_id = @job FOR UPDATE", connection, transaction);
            gate.Parameters.AddWithValue("job", lease.JobId);
            await gate.ExecuteScalarAsync(deadline.Token);
            Task<bool> Publish() => runner.PublishAsync(new Sc02AssessmentResultStore(publisher), lease, run, deadline.Token);
            Task<bool> Cancel() => new Sc02AssessmentLeaseStore(canceller).ApplyRevocationAsync(revocation, deadline.Token);

            var first = publishFirst ? Publish() : Cancel();
            await WaitForRowLockAsync(publishFirst ? publisherName : cancellerName, deadline.Token);
            var second = publishFirst ? Cancel() : Publish();
            await WaitForRowLockAsync(publishFirst ? cancellerName : publisherName, deadline.Token);
            await transaction.CommitAsync(deadline.Token);

            Assert.True(await first);
            Assert.False(await second);
            var detail = Assert.IsType<Sc02JobDetails>(await new Sc02AssessmentResultStore(database).ReadAsync(lease.JobId));
            Assert.Equal(publishFirst ? "Completed" : "Cancelled", detail.Status);
            Assert.Equal(publishFirst, detail.Result is not null);
            await access.MarkRevocationAppliedAsync(organization, revocation.Id, deadline.Token);
            await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
        }
    }

    private async Task WaitForRowLockAsync(string applicationName, CancellationToken token)
    {
        await using var probe = database.CreateCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE application_name = @name AND wait_event_type = 'Lock')
            """);
        probe.Parameters.AddWithValue("name", applicationName);
        while (await probe.ExecuteScalarAsync(token) is not true)
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
    }

    [PostgresFact]
    public async Task RecoveryGateAndPreparationKeepOldSessionsAndWorkClosed()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var generation = Guid.NewGuid();
        var nextGeneration = Guid.NewGuid();
        var access = new Sc02AccessStore(management);
        await using (var seed = management.CreateCommand(
            "INSERT INTO management_recovery_generation(generation) VALUES (@generation)"))
        {
            seed.Parameters.AddWithValue("generation", generation);
            await seed.ExecuteNonQueryAsync();
        }
        var session = Assert.IsType<(Guid AccountId, Guid SessionId)>(
            await access.StartSessionAsync(7000000999, default));
        var leases = new Sc02AssessmentLeaseStore(database);
        var running = await ClaimJobAsync(leases);
        var queued = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());

        await using var recovery = DatabaseConnections.OpenManagement(management.ConnectionString,
            development: true, nextGeneration.ToString());
        await using (var readiness = recovery.CreateCommand("SELECT 1"))
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await readiness.ExecuteScalarAsync());

        await PrepareAsync(management, "prepare-restored-management.sql");
        await PrepareAsync(database, "prepare-restored-tenant.sql");
        Assert.Null(await access.ValidateSessionAsync(session.AccountId, session.SessionId, default));
        Assert.Null(await access.GetMembershipAsync(organization, requester.AccountId, default));
        var results = new Sc02AssessmentResultStore(database);
        foreach (var job in new[] { running.JobId, queued })
        {
            var details = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(job));
            Assert.Equal(("Cancelled", "RestoreAuthorizationUnverified"), (details.Status, details.ReasonCode));
        }
        await using (var publishGeneration = management.CreateCommand(
            "INSERT INTO management_recovery_generation(generation) VALUES (@generation)"))
        {
            publishGeneration.Parameters.AddWithValue("generation", nextGeneration);
            await publishGeneration.ExecuteNonQueryAsync();
        }
        await using var cleared = recovery.CreateCommand("SELECT 1");
        Assert.Equal(1, await cleared.ExecuteScalarAsync());
        var reopened = new Sc02AccessStore(recovery);
        Assert.Null(await reopened.GetMembershipAsync(organization, requester.AccountId, default));
        Assert.Null(await reopened.ValidateSessionAsync(session.AccountId, session.SessionId, default));
        Assert.Null(await leases.FindNextQueuedAsync());

        static async Task PrepareAsync(NpgsqlDataSource target, string script)
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Recovery", script));
            await using var command = target.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task WebTenantConnectionRequiresAReadyOrganizationRegistration()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        await using var app = Vanta.Web.Program.Build([
            "--environment=Development",
            $"--Vanta:OrganizationId={Guid.NewGuid()}", $"--Vanta:ScopeId={scopeId}",
            $"--ConnectionStrings:Tenant={database.ConnectionString}", $"--ConnectionStrings:Management={management.ConnectionString}",
            "--GitHubLogin:ClientId=test-id", "--GitHubLogin:ClientSecret=test-secret",
            "--Logging:CallbackAudit:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics=Trace"
        ]);
        var configured = app.Services.GetRequiredService<NpgsqlDataSource>();

        await Assert.ThrowsAsync<TenantDatabaseUnavailableException>(async () =>
        {
            await using var connection = await configured.OpenConnectionAsync();
        });
    }

    [PostgresFact]
    public async Task TenantConnectionsVerifyBothTheDirectoryEntryAndThePhysicalDatabaseIdentity()
    {
        var organization = Guid.NewGuid();
        var otherOrganization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var firstDatabase = schema + "_a";
        var secondDatabase = schema + "_b";
        var created = new List<string>();
        try
        {
            await using var first = await CreateDatabaseAsync(firstDatabase, organization);
            await using var second = await CreateDatabaseAsync(secondDatabase, otherOrganization);
            await using (var register = management.CreateCommand("""
                UPDATE organization_directory SET database_name = @first WHERE organization_id = @organization;
                INSERT INTO organization VALUES (@other, 'Other lab');
                INSERT INTO organization_directory (organization_id, database_name, status, endpoint, web_credential_ref, worker_credential_ref)
                VALUES (@other, @second, 'Ready', 'lab', 'web', 'worker');
                """))
            {
                register.Parameters.AddWithValue("first", firstDatabase);
                register.Parameters.AddWithValue("second", secondDatabase);
                register.Parameters.AddWithValue("organization", organization);
                register.Parameters.AddWithValue("other", otherOrganization);
                await register.ExecuteNonQueryAsync();
            }

            var access = new Sc02AccessStore(management);
            await using var authorized = access.CreateBoundTenantDataSource(organization, first.ConnectionString, development: true);
            await using (var connection = await authorized.OpenConnectionAsync())
                Assert.Equal(firstDatabase, connection.Database);
            await using var otherAuthorized = access.CreateBoundTenantDataSource(otherOrganization, second.ConnectionString, development: true);
            await using (var connection = await otherAuthorized.OpenConnectionAsync())
                Assert.Equal(secondDatabase, connection.Database);

            await using var wrongDirectory = access.CreateBoundTenantDataSource(organization, second.ConnectionString, development: true);
            await Assert.ThrowsAsync<TenantDatabaseUnavailableException>(async () =>
            {
                await using var connection = await wrongDirectory.OpenConnectionAsync();
            });

            await using var swapMarker = first.CreateCommand("UPDATE tenant_identity SET organization_id = @other");
            swapMarker.Parameters.AddWithValue("other", otherOrganization);
            await swapMarker.ExecuteNonQueryAsync();
            Assert.True(await access.IsTenantReadyAsync(organization, firstDatabase, CancellationToken.None));
            await using var wrongIdentity = access.CreateBoundTenantDataSource(organization, first.ConnectionString, development: true);
            await Assert.ThrowsAsync<TenantDatabaseUnavailableException>(async () =>
            {
                await using var connection = await wrongIdentity.OpenConnectionAsync();
            });
        }
        finally
        {
            foreach (var name in created)
            {
                await using var drop = database.CreateCommand($"DROP DATABASE {name}");
                await drop.ExecuteNonQueryAsync();
            }
        }

        async Task<NpgsqlDataSource> CreateDatabaseAsync(string name, Guid owner)
        {
            // Both names come from this test's GUID, and only successful creations are removed.
            await using (var create = database.CreateCommand($"CREATE DATABASE {name}"))
                await create.ExecuteNonQueryAsync();
            created.Add(name);
            var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString)
            { Database = name, SearchPath = "public", Pooling = false };
            var newDatabase = NpgsqlDataSource.Create(settings.ConnectionString);
            try
            {
                var migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "005_tenant_identity.sql"));
                await using var seed = newDatabase.CreateCommand(migration + "\nINSERT INTO tenant_identity (organization_id) VALUES (@organization)");
                seed.Parameters.AddWithValue("organization", owner);
                await seed.ExecuteNonQueryAsync();
                return newDatabase;
            }
            catch
            {
                await newDatabase.DisposeAsync();
                throw;
            }
        }
    }

    private static async Task ChangeRoleAsync(NpgsqlDataSource management, Guid membershipId, string role)
    {
        await using var update = management.CreateCommand("UPDATE membership SET role = @role WHERE membership_id = @membership");
        update.Parameters.AddWithValue("role", role);
        update.Parameters.AddWithValue("membership", membershipId);
        await update.ExecuteNonQueryAsync();
    }

    private async Task<NpgsqlDataSource> SetupManagementAsync(Guid organization, string? lastMigration = null)
    {
        managementSchema = schema + "_admin";
        await using (var create = database.CreateCommand($"CREATE SCHEMA {managementSchema}"))
            await create.ExecuteNonQueryAsync();
        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString) { SearchPath = managementSchema };
        var management = NpgsqlDataSource.Create(settings.ConnectionString);
        foreach (var migration in ManagementMigrations())
        {
            if (lastMigration is not null && string.CompareOrdinal(Path.GetFileName(migration)[..3], lastMigration) > 0)
                break;
            await using var cmd = management.CreateCommand(await File.ReadAllTextAsync(migration));
            await cmd.ExecuteNonQueryAsync();
        }
        await using var seed = management.CreateCommand("""
            INSERT INTO account VALUES (@account, 101), (gen_random_uuid(), 102);
            INSERT INTO organization VALUES (@org, 'Lab');
            INSERT INTO membership VALUES (@membership, @org, @account, 'Evaluator', 'Active', 1);
            INSERT INTO github_link_registry VALUES (7000000042, @org, @connection, 'Active');
            INSERT INTO organization_directory (organization_id, database_name, status, endpoint, web_credential_ref, worker_credential_ref)
            VALUES (@org, current_database(), 'Ready', 'lab', 'lab-web', 'lab-worker');
            """);
        seed.Parameters.AddWithValue("account", requester.AccountId);
        seed.Parameters.AddWithValue("org", organization);
        seed.Parameters.AddWithValue("membership", requester.MembershipId);
        seed.Parameters.AddWithValue("connection", connectionId);
        await seed.ExecuteNonQueryAsync();
        await using var identity = database.CreateCommand("INSERT INTO tenant_identity (organization_id) VALUES (@org)");
        identity.Parameters.AddWithValue("org", organization);
        await identity.ExecuteNonQueryAsync();
        return management;
    }

    private static IEnumerable<string> ManagementMigrations() =>
        Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Management"), "*.sql").Order(StringComparer.Ordinal);

    private WebApplication BuildBrowserApp(Guid organization, Guid? selectedScope, NpgsqlDataSource management,
        HttpClient backchannel, NpgsqlDataSource? webRole = null, string[]? settings = null)
    {
        var app = Vanta.Web.Program.Build([
            "--environment=Development",
            "--urls=https://127.0.0.1:0", $"--Vanta:OrganizationId={organization}",
            .. (selectedScope is { } scope ? new[] { $"--Vanta:ScopeId={scope}" } : Array.Empty<string>()),
            $"--ConnectionStrings:Tenant={(webRole ?? database).ConnectionString}",
            $"--ConnectionStrings:Management={management.ConnectionString}",
            "--GitHubLogin:ClientId=test-id", "--GitHubLogin:ClientSecret=test-secret",
            "--Vanta:Provisioning:PerAccountLimit=3", "--Vanta:Provisioning:PendingLimit=20",
            .. settings ?? []
        ]);
        app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value
            .ConfigureHttpsDefaults(options => options.ServerCertificate = browserCertificate.Value);
        app.Services.GetRequiredService<IOptionsMonitor<OAuthOptions>>().Get("GitHub").Backchannel = backchannel;
        return app;
    }

    private readonly Lazy<X509Certificate2> browserCertificate = new(() =>
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Re-import the test identity so Windows TLS can open its private key during the handshake.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    });

    private async Task<Guid> SubmitCheckFromBrowserAsync(Guid organization, Guid scope, NpgsqlDataSource management,
        Sc02QueueProcessor worker, params string[] expectedContent)
    {
        var oauth = new LoginGitHub();
        using var backchannel = new HttpClient(oauth);
        await using var app = BuildBrowserApp(organization, scope, management, backchannel);
        await app.StartAsync();
        using var browser = MakeBrowser(new Uri(app.Urls.Single()));
        await SignInAsync(browser, oauth);
        var form = await browser.GetStringAsync("/");
        using var response = await PostAssessmentAsync(browser, FormValue(form, "requestKey"),
            FormValue(form, "__RequestVerificationToken"));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var resultUrl = Assert.IsType<Uri>(response.Headers.Location).OriginalString;

        Assert.True(await worker.RunNextAsync());
        var page = await browser.GetStringAsync(resultUrl);
        Assert.All(expectedContent, expected => Assert.Contains(expected, page));
        return Guid.Parse(resultUrl.Split('/')[^1]);
    }

    private HttpClient MakeBrowser(Uri address) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == browserCertificate.Value.Thumbprint
    })
    { BaseAddress = address };

    [ProviderAlias("CallbackAudit")]
    private sealed class OAuthCallbackLogs : ILoggerProvider
    {
        private int hasCallbackParameters;

        public bool HasCallbackParameters => Volatile.Read(ref hasCallbackParameters) != 0;

        public ILogger CreateLogger(string categoryName) => new CallbackLogger(this);

        public void Dispose() { }

        private sealed class CallbackLogger(OAuthCallbackLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                if (message.Contains("/signin-github?", StringComparison.Ordinal)
                    && (message.Contains("code=", StringComparison.Ordinal) || message.Contains("state=", StringComparison.Ordinal)))
                    Interlocked.Exchange(ref owner.hasCallbackParameters, 1);
            }
        }
    }

    private static async Task SignInAsync(HttpClient browser, LoginGitHub oauth)
    {
        using var challenge = await browser.GetAsync("/signin");
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var query = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        oauth.Challenge = query["code_challenge"].ToString();
        using var callback = await browser.GetAsync(QueryHelpers.AddQueryString("/signin-github",
            new Dictionary<string, string?> { ["state"] = query["state"].ToString(), ["code"] = "test-code" }));
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
    }

    private static async Task<HttpResponseMessage> PostAssessmentAsync(HttpClient browser, string requestKey, string? csrf)
    {
        var fields = new Dictionary<string, string> { ["requestKey"] = requestKey };
        if (csrf is not null)
            fields.Add("__RequestVerificationToken", csrf);
        using var content = new FormUrlEncodedContent(fields);
        return await browser.PostAsync("/assessments", content);
    }

    private static string FormValue(string html, string name)
    {
        var match = Regex.Match(html, $"name='{Regex.Escape(name)}' value='([^']+)'");
        Assert.True(match.Success, $"Form field '{name}' was missing.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private sealed class LoginGitHub : HttpMessageHandler
    {
        public long UserId { get; set; } = 101;
        public string Challenge { get; set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("https://github.com/login/oauth/access_token", request.RequestUri?.AbsoluteUri);
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(form["code_verifier"].ToString()));
                Assert.Equal(Challenge, WebEncoders.Base64UrlEncode(digest));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"test-user-token"}""") };
            }
            Assert.Equal("https://api.github.com/user", request.RequestUri?.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"id":{{UserId}}}""") };
        }
    }

    private async Task<AssessmentJobLease> ClaimJobAsync(Sc02AssessmentLeaseStore leases)
    {
        var jobId = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
        return Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(jobId,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
    }

    private async Task<string?> ReadPinnedReferenceAsync(Guid jobId)
    {
        await using var query = database.CreateCommand("SELECT resolved_branches ->> '9000000123' FROM work_job WHERE job_id = @job");
        query.Parameters.AddWithValue("job", jobId);
        return await query.ExecuteScalarAsync() as string;
    }

    [PostgresFact]
    public async Task PublishesPullRequestAndApprovalChecksWithIndependentJudgments()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        using var key = RSA.Create(2048);
        var prScope = Guid.NewGuid();
        await using var configure = database.CreateCommand("""
            UPDATE policy_version
            SET requirements = requirements || '{"SC-01":{"requirePullRequest":true}}';
            INSERT INTO assessment_scope (scope_id, connection_id, policy_version_id, name, selection)
            SELECT @scope, connection_id, policy_version_id, 'PR requirement',
                selection || '{"checkId":"SC-01"}' FROM assessment_scope
            """);
        configure.Parameters.AddWithValue("scope", prScope);
        await configure.ExecuteNonQueryAsync();
        var github = new BranchGitHub("main")
        {
            BeforeRead = request => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath switch
            {
                "/repos/example-org/example-repo/rules/branches/main" => new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        [{"type":"pull_request","ruleset_id":7,"ruleset_source_type":"Repository",
                          "ruleset_source":"example-org/example-repo","parameters":{"required_approving_review_count":0}}]
                        """)
                },
                "/repos/example-org/example-repo/rulesets/7" => new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"id":7,"source_type":"Repository","source":"example-org/example-repo",
                         "target":"branch","enforcement":"active","rules":[{"type":"pull_request"}]}
                        """)
                },
                "/repos/example-org/example-repo/branches/main/protection" => new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"required_pull_request_reviews":{"required_approving_review_count":0}}""")
                },
                _ => null
            })
        };
        using var http = new HttpClient(github);
        var results = new Sc02AssessmentResultStore(database);
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "test-id", key));
        var admission = new Sc02AssessmentJobStore(database);
        var prJob = await SubmitCheckFromBrowserAsync(organization, prScope, management, worker,
            "SC-01", "الشرط مفعّل", "BypassActorsUnavailable");
        var approvalsJob = await AcceptJobAsync(admission, NewRequest());
        Assert.True(await worker.RunNextAsync());

        var requirement = (await results.ReadAsync(prJob))!.Result!.Value;
        var approvals = (await results.ReadAsync(approvalsJob))!.Result!.Value;
        Assert.Equal("SC-01", requirement.GetProperty("check").GetString());
        Assert.Equal("Satisfied", requirement.GetProperty("verdict").GetString());
        Assert.True(requirement.GetProperty("observed").GetBoolean());
        Assert.Equal("SC-02", approvals.GetProperty("check").GetString());
        Assert.Equal("Violated", approvals.GetProperty("verdict").GetString());
        Assert.Equal(0, approvals.GetProperty("observed").GetInt32());
        Assert.Contains(requirement.GetProperty("evidence").EnumerateArray(), e =>
            e.GetProperty("reference").GetString() == "/repos/example-org/example-repo/rulesets/7?includes_parents=true"
            && e.GetProperty("limitation").GetString() == "BypassActorsUnavailable");
        Assert.DoesNotContain(approvals.GetProperty("evidence").EnumerateArray(), e =>
            e.GetProperty("reference").GetString()!.Contains("/rulesets/", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task PublishesForcePushRestrictionWithoutUsingThePullRequestOrApprovalSetting()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        using var key = RSA.Create(2048);
        await using var configure = database.CreateCommand("""
            UPDATE policy_version SET requirements = '{"SC-03":{"blockForcePush":true}}';
            UPDATE assessment_scope SET selection = selection || '{"checkId":"SC-03"}';
            """);
        await configure.ExecuteNonQueryAsync();
        var github = new BranchGitHub("main")
        {
            BeforeRead = request => Task.FromResult<HttpResponseMessage?>(
                request.RequestUri!.AbsolutePath == "/repos/example-org/example-repo/branches/main/protection"
                ? new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"allow_force_pushes":{"enabled":false},"enforce_admins":{"enabled":false}}
                        """)
                }
                : null)
        };
        using var http = new HttpClient(github);
        var results = new Sc02AssessmentResultStore(database);
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "test-id", key));
        var jobId = await SubmitCheckFromBrowserAsync(organization, scopeId, management, worker,
            "SC-03", "منع Force Push", "ForcePushBlocked");

        var details = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(jobId));
        Assert.Equal("Completed", details.Status);
        var result = details.Result!.Value;
        Assert.Equal("SC-03", result.GetProperty("check").GetString());
        Assert.Equal("Satisfied", result.GetProperty("verdict").GetString());
        Assert.Equal("ForcePushBlocked", result.GetProperty("reason").GetString());
        Assert.True(result.GetProperty("required").GetBoolean());
        Assert.True(result.GetProperty("observed").GetBoolean());
        var classic = Assert.Single(result.GetProperty("evidence").EnumerateArray(), e =>
            e.GetProperty("source").GetString() == "ClassicProtection");
        Assert.False(classic.GetProperty("fields").GetProperty("allowForcePushesEnabled").GetBoolean());
        Assert.False(classic.GetProperty("fields").GetProperty("administratorEnforcement").GetBoolean());
    }

    [PostgresFact]
    public async Task WorkerRefreshesOnlyTheAffectedReadAndRecordsSourceObservations()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        using var key = RSA.Create(2048);
        const string protection = "/repos/example-org/example-repo/branches/main/protection";
        const string rules = "/repos/example-org/example-repo/rules/branches/main?per_page=100";
        DateTime afterRules = default;
        var github = new BranchGitHub("main")
        {
            BeforeRead = request =>
            {
                if (request.RequestUri!.AbsolutePath != protection)
                    return Task.FromResult<HttpResponseMessage?>(null);
                if (request.Headers.Authorization?.Parameter == "test-installation-token-1")
                {
                    afterRules = DateTime.UtcNow;
                    return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.Unauthorized));
                }
                Assert.Equal("test-installation-token-2", request.Headers.Authorization?.Parameter);
                return Task.FromResult<HttpResponseMessage?>(null);
            }
        };
        using var http = new HttpClient(github);
        var results = new Sc02AssessmentResultStore(database);
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "test-id", key));
        var jobId = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());

        Assert.True(await worker.RunNextAsync());
        Assert.Equal(2, github.TokenRequests);
        Assert.Equal(2, github.Paths.Count(path => path == protection));
        Assert.Single(github.Paths, path => path == "/repos/example-org/example-repo/rules/branches/main");
        var evidence = (await results.ReadAsync(jobId))!.Result!.Value.GetProperty("evidence").EnumerateArray()
            .ToDictionary(item => item.GetProperty("source").GetString()!);
        Assert.Equal(rules, evidence["Rulesets"].GetProperty("reference").GetString());
        Assert.Equal(protection, evidence["ClassicProtection"].GetProperty("reference").GetString());
        Assert.True(evidence["Rulesets"].GetProperty("collectedAt").GetDateTime().ToUniversalTime() <= afterRules);
        Assert.True(evidence["ClassicProtection"].GetProperty("collectedAt").GetDateTime().ToUniversalTime() > afterRules);
    }

    [PostgresFact]
    public async Task UnauthorizedReadDoesNotRaiseTheAdministrationPermissionAfterLabGrantWasDenied()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        await using (var policy = database.CreateCommand("""
            UPDATE policy_version SET requirements = '{"SC-10":{"approvedBypassActors":[]}}';
            UPDATE assessment_scope SET selection = jsonb_set(selection, '{checkId}', '"SC-10"');
            """))
            await policy.ExecuteNonQueryAsync();
        using var key = RSA.Create(2048);
        var github = new BranchGitHub("main")
        {
            ReadTokenPermissions = (attempt, permissions) =>
                Assert.Equal(attempt == 1 ? "write" : "read", permissions.GetProperty("administration").GetString()),
            TokenResponse = attempt => attempt == 1 ? new(HttpStatusCode.UnprocessableEntity) : new(HttpStatusCode.Created)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    token = $"test-installation-token-{attempt}",
                    permissions = new { administration = "read" }
                }))
            },
            BeforeRead = request => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath switch
            {
                "/repos/example-org/example-repo/branches/main"
                    when request.Headers.Authorization?.Parameter == "test-installation-token-2" => new(HttpStatusCode.Unauthorized),
                "/repos/example-org/example-repo/rules/branches/main" => new(HttpStatusCode.OK) { Content = new StringContent("[]") },
                _ => null
            })
        };
        using var http = new HttpClient(github);
        var results = new Sc02AssessmentResultStore(database);
        var issuer = new GitHubInstallationTokenIssuer(http, "lab-app", key, new GitHubLabEvidenceScope("lab-app", 987, 9000000123));
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)), issuer);
        var job = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());

        Assert.True(await worker.RunNextAsync());

        Assert.Equal(3, github.TokenRequests);
        Assert.Equal("NotApplicable", (await results.ReadAsync(job))!.Result!.Value.GetProperty("verdict").GetString());
    }

    [PostgresFact]
    public async Task WorkerDoesNotRefreshWhenAuthorityIsRevokedDuringTheRead()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        using var key = RSA.Create(2048);
        const string protection = "/repos/example-org/example-repo/branches/main/protection";
        var github = new BranchGitHub("main")
        {
            BeforeRead = async request =>
            {
                if (request.RequestUri!.AbsolutePath != protection)
                    return null;
                await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
        };
        using var http = new HttpClient(github);
        var results = new Sc02AssessmentResultStore(database);
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "test-id", key));
        var jobId = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());

        Assert.True(await worker.RunNextAsync());
        Assert.Equal(1, github.TokenRequests);
        Assert.Equal(protection, github.Paths[^1]);
        Assert.Equal(new Sc02JobDetails("Cancelled", null, "AuthorizationRevoked"), await results.ReadAsync(jobId));
    }

    [PostgresFact]
    public async Task LegacyCooldownImportRetriesAfterFailureAndIsSharedAcrossManagedPolls()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var access = new Sc02AccessStore(management);
        var leases = new Sc02AssessmentLeaseStore(database);
        var job = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
        var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(job,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
        Assert.True(await leases.RecordFailureAsync(lease, "InstallationTokenRateLimited", DateTime.UtcNow.AddMinutes(5)));

        await using (var reject = management.CreateCommand(
            "ALTER TABLE github_api_cooldown ADD CONSTRAINT test_import CHECK (app_identity <> 'fixture')"))
            await reject.ExecuteNonQueryAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(() => Import(access));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        await using (var allow = management.CreateCommand("ALTER TABLE github_api_cooldown DROP CONSTRAINT test_import"))
            await allow.ExecuteNonQueryAsync();
        await Import(access);
        Assert.Equal(0L, Assert.Single(await access.ReadGitHubCooldownsAsync("fixture", default)));

        // The old tenant row still exists. Re-importing it would recreate the deleted central row.
        await using (var clear = management.CreateCommand("DELETE FROM github_api_cooldown WHERE app_identity = 'fixture'"))
            await clear.ExecuteNonQueryAsync();
        await Import(access);
        Assert.Empty(await access.ReadGitHubCooldownsAsync("fixture", default));
        await Import(access, "second-app");
        Assert.Equal(0L, Assert.Single(await access.ReadGitHubCooldownsAsync("second-app", default)));
        await Import(new Sc02AccessStore(management));
        Assert.Equal(0L, Assert.Single(await access.ReadGitHubCooldownsAsync("fixture", default)));

        Task Import(Sc02AccessStore shared, string app = "fixture") =>
            shared.ImportLegacyGitHubCooldownsAsync(organization, app, new Sc02AssessmentLeaseStore(database), default);
    }

    [PostgresTheory]
    [InlineData("current")]
    [InlineData("legacy")]
    [InlineData("revoked")]
    public async Task RateLimitDefersOtherJobsForTheSameInstallationButLetsAnIndependentOneRun(string initialState)
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        using var key = RSA.Create(2048);
        var otherScope = Guid.NewGuid();
        var otherConnection = Guid.NewGuid();
        await using (var setup = database.CreateCommand("""
            INSERT INTO github_connection VALUES (@connection, 7000000043, 988, 'Active', '[9000000124]');
            INSERT INTO assessment_scope (scope_id, connection_id, policy_version_id, name, selection)
            SELECT @scope, @connection, policy_version_id, 'Independent installation',
                '{"checkId":"SC-02","branchMode":"Default","repositoryId":9000000124,"owner":"other-org","repository":"other-repo"}'
            FROM assessment_scope
            """))
        {
            setup.Parameters.AddWithValue("connection", otherConnection);
            setup.Parameters.AddWithValue("scope", otherScope);
            await setup.ExecuteNonQueryAsync();
        }
        await using (var link = management.CreateCommand(
            "INSERT INTO github_link_registry VALUES (7000000043, @org, @connection, 'Active')"))
        {
            link.Parameters.AddWithValue("org", organization);
            link.Parameters.AddWithValue("connection", otherConnection);
            await link.ExecuteNonQueryAsync();
        }

        var second = new AssessmentRequester(Guid.NewGuid(), Guid.NewGuid(), 1);
        await using (var member = management.CreateCommand("""
            INSERT INTO account VALUES (@account, 103);
            INSERT INTO membership (membership_id, organization_id, account_id, role, status)
            VALUES (@membership, @org, @account, 'Evaluator', 'Active');
            """))
        {
            member.Parameters.AddWithValue("account", second.AccountId);
            member.Parameters.AddWithValue("membership", second.MembershipId);
            member.Parameters.AddWithValue("org", organization);
            await member.ExecuteNonQueryAsync();
        }

        var calls = new List<string>();
        using var http = new HttpClient(new ScriptedGitHub(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            if (request.Method == HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"token":"lab-token"}""") };
            var independent = path.StartsWith("/repos/other-org/", StringComparison.Ordinal);
            if (!independent && path.EndsWith("/rules/branches/main", StringComparison.Ordinal))
            {
                var limit = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limit.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(4));
                return limit;
            }
            var body = path switch
            {
                "/repos/example-org/example-repo" => """{"id":9000000123,"owner":{"id":7000000042},"default_branch":"main"}""",
                "/repos/other-org/other-repo" => """{"id":9000000124,"owner":{"id":7000000043},"default_branch":"main"}""",
                var ending when ending.EndsWith("/protection", StringComparison.Ordinal) =>
                    """{"required_pull_request_reviews":{"required_approving_review_count":2}}""",
                var ending when ending.EndsWith("/rules/branches/main", StringComparison.Ordinal) => "[]",
                _ => """{"name":"main"}"""
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }, async request =>
        {
            if (initialState == "revoked" && request.RequestUri!.AbsolutePath == "/repos/example-org/example-repo/rules/branches/main")
                await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
        }));
        var results = new Sc02AssessmentResultStore(database);
        Sc02QueueProcessor NewWorker() => new(organization, new Sc02AccessStore(management),
            new Sc02AssessmentLeaseStore(database), results, new Sc02JobRunner(new GitHubRepositoryReader(http)),
            new GitHubInstallationTokenIssuer(http, "test-id", key));
        var admission = new Sc02AssessmentJobStore(database);
        var running = await AcceptJobAsync(admission, NewRequest());
        if (initialState == "legacy")
        {
            var leases = new Sc02AssessmentLeaseStore(database);
            var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(running,
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
            Assert.True(await leases.RecordFailureAsync(lease, "RateLimited", DateTime.UtcNow.AddMinutes(4)));
        }
        else
        {
            Assert.True(await NewWorker().RunNextAsync());
        }
        Assert.Equal(initialState == "revoked" ? "Cancelled" : "RetryWaiting", (await results.ReadAsync(running))?.Status);
        var sameBucket = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(second, NewRequest())).JobId;
        var differentBucket = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(
            second, NewRequest() with { ScopeId = otherScope })).JobId;

        Assert.True(await NewWorker().RunNextAsync());
        Assert.Equal("Queued", (await results.ReadAsync(sameBucket))?.Status);
        Assert.Equal("Completed", (await results.ReadAsync(differentBucket))?.Status);
        Assert.False(await NewWorker().RunNextAsync());
        Assert.Equal(initialState == "legacy" ? 0 : 1, calls.Count(path => path == "/app/installations/987/access_tokens"));
        Assert.Single(calls, path => path == "/app/installations/988/access_tokens");
    }

    [PostgresFact]
    public async Task RetriesOnlyAnUnresolvedJudgmentAndRecordsDiagnosticsPerEvidenceRead()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        using var key = RSA.Create(2048);
        var approvals = 1;
        var branchReadsDuringChange = 0;
        var classicChanges = false;
        var github = new BranchGitHub("main")
        {
            BeforeRead = request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                HttpResponseMessage? response = null;
                if (path.EndsWith("/rules/branches/main", StringComparison.Ordinal))
                {
                    if (request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal))
                        return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.ServiceUnavailable));
                    response = new(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$$"""
                            [{"type":"pull_request","ruleset_id":7,"ruleset_source_type":"Repository",
                              "ruleset_source":"example-org/example-repo","parameters":{"required_approving_review_count":{{{approvals}}}}}]
                            """)
                    };
                    response.Headers.TryAddWithoutValidation("Link",
                        """<https://api.github.com/repos/example-org/example-repo/rules/branches/main?per_page=100&page=2>; rel="next" """);
                }
                else if (path.EndsWith("/protection", StringComparison.Ordinal))
                    response = new(HttpStatusCode.OK)
                    {
                        Content = new StringContent(classicChanges
                            ? """{"required_pull_request_reviews":{"required_approving_review_count":3}}"""
                            : """{"required_pull_request_reviews":null}""")
                    };
                else if (classicChanges && path.EndsWith("/branches/main", StringComparison.Ordinal))
                    response = new(HttpStatusCode.OK)
                    {
                        Content = new StringContent(++branchReadsDuringChange < 3
                            ? """{"name":"main","protected":true,"protection":{"enabled":true}}"""
                            : """{"name":"main","protected":false,"protection":{"enabled":false}}""")
                    };
                return Task.FromResult(response);
            }
        };
        using var http = new HttpClient(github);
        var results = new Sc02AssessmentResultStore(database);
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "test-id", key));
        var admission = new Sc02AssessmentJobStore(database);
        var unresolved = await AcceptJobAsync(admission, NewRequest());

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            Assert.True(await worker.RunNextAsync());
            var state = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(unresolved));
            Assert.Equal(attempt < 3 ? "RetryWaiting" : "Failed", state.Status);
            Assert.Null(state.Result);
            if (attempt < 3)
            {
                await using var elapsed = database.CreateCommand("UPDATE work_job SET available_at = clock_timestamp() WHERE job_id = @job");
                elapsed.Parameters.AddWithValue("job", unresolved);
                await elapsed.ExecuteNonQueryAsync();
            }
        }

        approvals = 2;
        var decisive = await AcceptJobAsync(admission, NewRequest());
        Assert.True(await worker.RunNextAsync());
        var detail = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(decisive));
        Assert.Equal("Partial", detail.Status);
        var result = detail.Result!.Value;
        Assert.Equal("Satisfied", result.GetProperty("verdict").GetString());
        var reads = result.GetProperty("evidence").EnumerateArray()
            .Where(read => read.GetProperty("source").GetString() == "Rulesets").ToArray();
        Assert.Equal(2, reads.Length);
        var success = Assert.Single(reads, read => read.GetProperty("readStatus").GetString() == "Succeeded");
        var failure = Assert.Single(reads, read => read.GetProperty("readStatus").GetString() == "Failed");
        Assert.Equal(200, success.GetProperty("httpStatus").GetInt32());
        Assert.Equal(JsonValueKind.Null, success.GetProperty("limitation").ValueKind);
        Assert.Equal(503, failure.GetProperty("httpStatus").GetInt32());
        Assert.Equal("HttpError", failure.GetProperty("limitation").GetString());
        Assert.EndsWith("?per_page=100&page=2", failure.GetProperty("reference").GetString());
        Assert.All(reads, read => Assert.Equal("HttpError", read.GetProperty("coverageLimitation").GetString()));

        classicChanges = true;
        var duringChange = await AcceptJobAsync(admission, NewRequest());
        Assert.True(await worker.RunNextAsync());
        var withConflict = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(duringChange)).Result!.Value;
        Assert.Equal("Satisfied", withConflict.GetProperty("verdict").GetString());
        Assert.Equal(2, withConflict.GetProperty("observed").GetInt32());
        var classic = Assert.Single(withConflict.GetProperty("evidence").EnumerateArray(),
            read => read.GetProperty("source").GetString() == "ClassicProtection");
        Assert.Equal(3, classic.GetProperty("fields").GetProperty("requiredApprovingReviewCount").GetInt32());
        Assert.Equal("ConflictingEvidence", classic.GetProperty("coverageLimitation").GetString());
        var signals = withConflict.GetProperty("evidence").EnumerateArray()
            .Where(e => e.GetProperty("source").GetString() == "Branch")
            .Select(e => e.GetProperty("fields").GetProperty("classicProtectionEnabled").GetBoolean());
        Assert.Equal(new[] { false, true }, signals.Order());
    }

    [PostgresTheory]
    [InlineData("hidden", "Inconclusive", "Partial")]
    [InlineData("empty", "Satisfied", "Completed")]
    [InlineData("no-rules", "NotApplicable", "Completed")]
    [InlineData("approved", "Satisfied", "Completed")]
    [InlineData("wrong-mode", "Violated", "Completed")]
    [InlineData("missing-mode", "Inconclusive", "Partial")]
    [InlineData("missing-policy", "Inconclusive", "Partial")]
    [InlineData("changed-group", "Inconclusive", "Partial")]
    [InlineData("recovers-changed-group", "Satisfied", "Completed")]
    [InlineData("reverifies-after-changed-group", "Violated", "Completed")]
    [InlineData("transient-detail", null, "RetryWaiting")]
    [InlineData("violation-with-hidden-group", "Violated", "Partial")]
    [InlineData("two-findings-partially-reverified", "Violated", "Completed")]
    public async Task PublishesSc10JudgmentsOnlyFromBoundRulesetEvidence(string input, string? verdict, string status)
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        const string approval = """
            [{"rulesetId":7,"sourceType":"Repository","source":"EXAMPLE-ORG/EXAMPLE-REPO","actorType":"Team","actorId":42,"bypassMode":"pull_request"}]
            """;
        var policy = input switch
        {
            "missing-policy" => """{"SC-10":{}}""",
            "approved" or "wrong-mode" or "missing-mode" => """{"SC-10":{"approvedBypassActors":""" + approval + "}}",
            "empty" => """{"SC-10":{}}""",
            _ => """{"SC-10":{"approvedBypassActors":[]}}"""
        };
        await using (var configure = database.CreateCommand("""
            UPDATE policy_version SET requirements = @policy::jsonb;
            UPDATE assessment_scope SET selection = selection || '{"checkId":"SC-10"}';
            """))
        {
            configure.Parameters.AddWithValue("policy", policy);
            await configure.ExecuteNonQueryAsync();
        }
        var detailReads = 0;
        var afterRemediation = false;
        var github = new BranchGitHub("main")
        {
            BeforeRead = request =>
            {
                const string rule = """{"type":"pull_request","ruleset_id":7,"ruleset_source_type":"Repository","ruleset_source":"example-org/example-repo"}""";
                const string inherited = """{"type":"deletion","ruleset_id":8,"ruleset_source_type":"Organization","ruleset_source":"example-org"}""";
                var path = request.RequestUri!.AbsolutePath;
                string? body = null;
                if (path.EndsWith("/rules/branches/main", StringComparison.Ordinal))
                {
                    var rules = input == "no-rules" ? "" : rule;
                    if (input is "violation-with-hidden-group" or "two-findings-partially-reverified")
                        rules += "," + inherited;
                    body = "[" + rules + "]";
                }
                else if (path.EndsWith("/rulesets/7", StringComparison.Ordinal))
                {
                    detailReads++;
                    if (input == "transient-detail")
                        return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.ServiceUnavailable));
                    var actors = input switch
                    {
                        "hidden" => "",
                        "empty" or "recovers-changed-group" => ""","bypass_actors":[]""",
                        "reverifies-after-changed-group" when afterRemediation => ""","bypass_actors":[]""",
                        "two-findings-partially-reverified" when afterRemediation => ""","bypass_actors":[]""",
                        "approved" => ""","bypass_actors":[{"actor_type":"Team","actor_id":42,"bypass_mode":"pull_request"}]""",
                        "wrong-mode" => ""","bypass_actors":[{"actor_type":"Team","actor_id":42,"bypass_mode":"always"}]""",
                        _ => ""","bypass_actors":[{"actor_type":"Team","actor_id":42}]"""
                    };
                    body = """{"id":7,"source_type":"Repository","source":"example-org/example-repo","target":"branch","enforcement":"active","rules":[{"type":"pull_request"}]"""
                        + actors + "}";
                    if (input == "changed-group" || input == "recovers-changed-group" && detailReads == 1
                        || input == "reverifies-after-changed-group" && afterRemediation && detailReads == 2)
                        body = body.Replace("example-org/example-repo", "example-org/different-repo", StringComparison.Ordinal);
                }
                else if (path.EndsWith("/rulesets/8", StringComparison.Ordinal))
                {
                    body = """{"id":8,"source_type":"Organization","source":"example-org","target":"branch","enforcement":"active","rules":[{"type":"deletion"}]"""
                        + (input == "two-findings-partially-reverified" && !afterRemediation
                            ? ""","bypass_actors":[{"actor_type":"Team","actor_id":43,"bypass_mode":"always"}]""" : "") + "}";
                }
                Assert.DoesNotContain("/protection", path);
                return Task.FromResult(body is null ? null :
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            }
        };
        using var key = RSA.Create(2048);
        using var http = new HttpClient(github);
        var results = new Sc02AssessmentResultStore(database);
        var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management),
            new Sc02AssessmentLeaseStore(database), results, new Sc02JobRunner(new GitHubRepositoryReader(http)),
            new GitHubInstallationTokenIssuer(http, "test-id", key));

        Guid job;
        if (input == "hidden")
            job = await SubmitCheckFromBrowserAsync(organization, scopeId, management, worker,
                "SC-10", "غير محسوم", "BypassActorsUnavailable");
        else
        {
            job = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
            Assert.True(await worker.RunNextAsync());
        }
        var detail = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(job));
        Assert.Equal(status, detail.Status);
        if (verdict is null)
        {
            Assert.Null(detail.Result);
            Assert.Equal("HttpError", detail.ReasonCode);
            return;
        }
        var result = detail.Result!.Value;
        Assert.Equal("SC-10", result.GetProperty("check").GetString());
        Assert.Equal(verdict, result.GetProperty("verdict").GetString());
        var evidence = result.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Contains(evidence, read => read.GetProperty("source").GetString() == "Rulesets");
        if (input is "hidden" or "violation-with-hidden-group")
            Assert.Contains(evidence, read => read.GetProperty("limitation").GetString() == "BypassActorsUnavailable");
        if (input is "changed-group" or "recovers-changed-group")
        {
            Assert.Equal(2, detailReads);
            Assert.Contains(evidence, read => read.GetProperty("coverageLimitation").GetString() == "RulesetChangedDuringCollection");
        }
        if (input == "recovers-changed-group")
        {
            var report = Assert.Single(await results.ReadReportItemsAsync(job, default));
            Assert.Equal("RulesetBypass", report.EvidenceSource);
            var reportProof = Assert.Single(evidence, read => read.GetProperty("evidenceId").GetGuid() == report.EvidenceId);
            Assert.False(reportProof.GetProperty("fields").TryGetProperty("superseded", out _));
        }
        if (input == "approved")
        {
            using var approvedActors = JsonDocument.Parse(approval);
            using var unobservedActors = JsonDocument.Parse(approval.Replace("\"actorId\":42", "\"actorId\":43", StringComparison.Ordinal));
            var references = new PolicyBypassReferences(database, new Sc02AccessStore(management));
            Assert.True(await references.AreVerifiedAsync(organization, approvedActors.RootElement, default));
            Assert.False(await references.AreVerifiedAsync(organization, unobservedActors.RootElement, default));
            Assert.False(await references.AreVerifiedAsync(Guid.NewGuid(), approvedActors.RootElement, default));
        }
        if (input == "reverifies-after-changed-group")
        {
            var findings = new FindingStore(database);
            var original = Assert.Single(await findings.ReadListAsync(job, default));
            var admission = new Sc02AssessmentJobStore(database);
            var comparisonJob = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedReverificationAsync(
                requester, new(Guid.NewGuid(), job, null), connectionId, 7000000042, default));
            afterRemediation = true;
            Assert.True(await worker.RunNextAsync());
            Assert.Equal(3, detailReads);
            var comparison = Assert.Single(await findings.ReadComparisonsAsync(comparisonJob.JobId, default));
            Assert.Equal("Resolved", comparison.Outcome);
            Assert.True(comparison.Applied);
            Assert.Equal("VerifiedResolved", (await findings.ReadAsync(comparison.FindingId, default))!.Finding.Status);
            Assert.Equal(original.Id, comparison.FindingId);
            var saved = (await results.ReadAsync(comparisonJob.JobId))!.Result!.Value;
            var readings = saved.GetProperty("evidence").EnumerateArray().ToArray();
            Assert.Contains(readings, read => read.GetProperty("coverageLimitation").GetString() == "RulesetChangedDuringCollection"
                && read.GetProperty("fields").GetProperty("superseded").GetBoolean());
            var proof = Assert.Single(readings, read => read.GetProperty("evidenceId").GetGuid() == comparison.EvidenceId);
            Assert.False(proof.GetProperty("fields").TryGetProperty("superseded", out _));
        }
        else if (input == "two-findings-partially-reverified")
        {
            var findings = new FindingStore(database);
            var before = await findings.ReadListAsync(job, default);
            Assert.Equal(2, before.Count);
            var admission = new Sc02AssessmentJobStore(database);
            var comparisonJob = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedReverificationAsync(
                requester, new(Guid.NewGuid(), job, null), connectionId, 7000000042, default));
            afterRemediation = true;
            Assert.True(await worker.RunNextAsync());
            var comparisons = await findings.ReadComparisonsAsync(comparisonJob.JobId, default);
            var closed = Assert.Single(comparisons, comparison => comparison.Outcome == "Resolved");
            var unknown = Assert.Single(comparisons, comparison => comparison.Outcome == "Inconclusive");
            Assert.True(closed.Applied);
            Assert.False(unknown.Applied);
            Assert.Contains("Repository", (await findings.ReadAsync(closed.FindingId, default))!.Finding.Subject);
            Assert.Equal("Open", (await findings.ReadAsync(unknown.FindingId, default))!.Finding.Status);
            var history = await results.ReadPublishedAsync(null, 1, default);
            Assert.Equal(2, history.Count);
            Assert.All(history, item => Assert.Equal(comparisonJob.JobId, item.JobId));
            Assert.Contains(history, item => item.FindingId == closed.FindingId && item.Applied
                && item.EvidenceId == closed.EvidenceId && item.Change == "Resolved");
            Assert.Contains(history, item => item.FindingId == unknown.FindingId && !item.Applied
                && item.EvidenceId is null && item.Change == "Inconclusive");
            var previousPage = await results.ReadPublishedAsync(comparisonJob.JobId, 1, default);
            Assert.Equal(2, previousPage.Count);
            Assert.All(previousPage, item => { Assert.Equal(job, item.JobId); Assert.Equal("Opened", item.Change); });
            var saved = (await results.ReadAsync(comparisonJob.JobId))!.Result!.Value;
            var proof = Assert.Single(saved.GetProperty("evidence").EnumerateArray(), e =>
                e.GetProperty("evidenceId").GetGuid() == closed.EvidenceId);
            Assert.Equal(7, proof.GetProperty("fields").GetProperty("rulesetId").GetInt32());

            // Rechecking only the other team still collects fresh evidence for the resolved team.
            afterRemediation = false;
            var selective = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedReverificationAsync(
                requester, new(Guid.NewGuid(), job, unknown.FindingId), connectionId, 7000000042, default));
            Assert.True(await worker.RunNextAsync());
            var selected = Assert.Single(await findings.ReadComparisonsAsync(selective.JobId, default));
            Assert.Equal(unknown.FindingId, selected.FindingId);
            Assert.Equal("StillViolated", selected.Outcome);
            Assert.True(selected.Applied);
            var reopened = (await findings.ReadAsync(closed.FindingId, default))!;
            Assert.Equal("Open", reopened.Finding.Status);
            Assert.Equal(selective.JobId, reopened.LatestJobId);
            Assert.Equal(2, reopened.Occurrences.Count);
            Assert.Single(reopened.Events, entry => entry.Kind == "Reopened");
        }
        else if (verdict == "Violated")
        {
            await using var finding = database.CreateCommand("""
                SELECT f.status, e.selected_fields #>> '{values,rulesetId}'
                FROM finding f JOIN finding_occurrence o USING (finding_id)
                JOIN assessment a USING (assessment_id)
                JOIN check_result_evidence link ON link.check_result_id = o.check_result_id
                    AND link.evidence_id = o.primary_evidence_id
                JOIN evidence e ON e.evidence_id = link.evidence_id
                WHERE a.job_id = @job
                """);
            finding.Parameters.AddWithValue("job", job);
            await using var row = await finding.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal("Open", row.GetString(0));
            Assert.Equal("7", row.GetString(1));
            Assert.False(await row.ReadAsync());
            if (input == "violation-with-hidden-group")
                Assert.True(Assert.Single(await results.ReadPublishedAsync(null, 1, default)).Partial);
            if (input == "wrong-mode")
            {
                var repeated = await AcceptJobAsync(new Sc02AssessmentJobStore(database), NewRequest());
                Assert.True(await worker.RunNextAsync());
                var item = Assert.Single(await results.ReadPublishedAsync(null, 1, default));
                Assert.Equal(repeated, item.JobId);
                Assert.Equal("ObservedAgain", item.Change);
                Assert.NotNull(item.EvidenceId);
            }
        }
    }

    private sealed class ScriptedGitHub(Func<HttpRequestMessage, HttpResponseMessage> reply,
        Func<HttpRequestMessage, Task>? beforeReply = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (beforeReply is not null)
                await beforeReply(request);
            return reply(request);
        }
    }

    [PostgresFact]
    public async Task PartialCatalogViolationPublishesAndPreservesTheInstallationCooldown()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        await using (var setup = database.CreateCommand("""
            UPDATE policy_version SET requirements = '{"SC-18":{"approvedWriteKeyIds":[]}}';
            UPDATE assessment_scope SET selection = selection || '{"checkId":"SC-18"}';
            """))
            await setup.ExecuteNonQueryAsync();
        await using var installation = database.CreateCommand("SELECT installation_id FROM github_connection");
        var installationId = Assert.IsType<long>(await installation.ExecuteScalarAsync());
        var reset = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(6).ToUnixTimeSeconds());
        var requests = new List<string>();
        var github = new BranchGitHub("main")
        {
            BeforeRead = request =>
            {
                var address = request.RequestUri!;
                requests.Add(address.PathAndQuery);
                if (!address.AbsolutePath.EndsWith("/keys", StringComparison.Ordinal))
                    return Task.FromResult<HttpResponseMessage?>(null);
                if (address.Query.Contains("&page=2", StringComparison.Ordinal))
                {
                    var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new(reset);
                    return Task.FromResult<HttpResponseMessage?>(limited);
                }
                var page = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"id":41,"read_only":false}]""")
                };
                page.Headers.TryAddWithoutValidation("Link", $"<{address.AbsoluteUri}&page=2>; rel=\"next\"");
                return Task.FromResult<HttpResponseMessage?>(page);
            }
        };
        using var key = RSA.Create(2048);
        using var http = new HttpClient(github);
        var access = new Sc02AccessStore(management);
        var results = new Sc02AssessmentResultStore(database);
        var jobs = new Sc02AssessmentJobStore(database);
        var worker = new Sc02QueueProcessor(organization, access, new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)),
            new GitHubInstallationTokenIssuer(http, "test-id", key));
        var original = await AcceptJobAsync(jobs, NewRequest());
        var sibling = await AcceptJobAsync(jobs, NewRequest());

        Assert.True(await worker.RunNextAsync());
        var details = Assert.IsType<Sc02JobDetails>(await results.ReadAsync(original));
        Assert.Equal("Partial", details.Status);
        var published = details.Result!.Value;
        Assert.Equal("Violated", published.GetProperty("verdict").GetString());
        Assert.Contains("Some relevant evidence could not be verified.", published.GetProperty("explanation").GetString());
        Assert.Contains("page=2", requests[^1]);
        Assert.Equal([installationId], await access.ReadGitHubCooldownsAsync("test-id", default));
        await using var saved = management.CreateCommand("""
            SELECT retry_not_before FROM github_api_cooldown WHERE app_identity = 'test-id' AND installation_id = @installation
            """);
        saved.Parameters.AddWithValue("installation", installationId);
        Assert.Equal(reset.UtcDateTime, Assert.IsType<DateTime>(await saved.ExecuteScalarAsync()));

        var calls = requests.Count;
        Assert.False(await worker.RunNextAsync());
        Assert.Equal(calls, requests.Count);
        Assert.Equal("Queued", (await results.ReadAsync(sibling))?.Status);
    }

    [PostgresFact]
    public async Task TokenErrorsSettleJobsAndRespectGitHubRateLimitTiming()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        using var key = RSA.Create(2048);
        var expectedReset = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(6).ToUnixTimeSeconds());
        var github = new BranchGitHub("main")
        {
            TokenResponse = count =>
            {
                if (count == 1)
                    return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"token":[]}""") };
                var limit = new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""{"message":"You have exceeded a secondary rate limit."}""")
                };
                if (count == 2)
                {
                    limit.Headers.Add("X-RateLimit-Remaining", "0");
                    limit.Headers.Add("X-RateLimit-Reset", expectedReset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
                    limit.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(20));
                }
                return limit;
            }
        };
        using var http = new HttpClient(github);
        var results = new Sc02AssessmentResultStore(database);
        using var githubReads = new SemaphoreSlim(1);
        Sc02QueueProcessor NewWorker() => new(organization, new Sc02AccessStore(management), new Sc02AssessmentLeaseStore(database),
            results, new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "test-id", key), githubReads);
        var worker = NewWorker();
        var admission = new Sc02AssessmentJobStore(database);
        var malformed = await AcceptJobAsync(admission, NewRequest());
        var limited = await AcceptJobAsync(admission, NewRequest());
        Assert.True(await worker.RunNextAsync());
        Assert.Equal(new Sc02JobDetails("Failed", null, "InstallationTokenInvalidResponse"), await results.ReadAsync(malformed));
        var waiting = await AcceptJobAsync(admission, NewRequest());
        await githubReads.WaitAsync();
        var started = worker.RunNextAsync();
        var competing = NewWorker().RunNextAsync();
        Assert.Equal(1, github.TokenRequests);
        githubReads.Release();
        Assert.Single(await Task.WhenAll(started, competing), processed => processed);
        Assert.Equal(new Sc02JobDetails("RetryWaiting", null, "InstallationTokenRateLimited"), await results.ReadAsync(limited));
        Assert.Equal("Queued", (await results.ReadAsync(waiting))?.Status);

        await using var retryAt = database.CreateCommand("SELECT available_at FROM work_job WHERE job_id = @job");
        retryAt.Parameters.AddWithValue("job", limited);
        Assert.Equal(expectedReset.UtcDateTime, Assert.IsType<DateTime>(await retryAt.ExecuteScalarAsync()));
        Assert.False(await worker.RunNextAsync());

        await using var elapsed = database.CreateCommand("UPDATE work_job SET available_at = clock_timestamp() WHERE job_id = @job");
        elapsed.Parameters.AddWithValue("job", limited);
        await elapsed.ExecuteNonQueryAsync();
        await using var cooldownElapsed = management.CreateCommand(
            "UPDATE github_api_cooldown SET retry_not_before = clock_timestamp()");
        await cooldownElapsed.ExecuteNonQueryAsync();
        var before = DateTime.UtcNow;
        Assert.True(await worker.RunNextAsync());
        Assert.InRange(Assert.IsType<DateTime>(await retryAt.ExecuteScalarAsync()), before.AddMinutes(2), DateTime.UtcNow.AddMinutes(2));
        Assert.Equal(3, github.TokenRequests);
        Assert.All(github.Paths, path => Assert.StartsWith("/app/installations/", path));
    }

    [PostgresFact]
    public async Task UpgradingFindingsPreservesPublishedResultsAndExistingRuntimeRoles()
    {
        var previousSchema = schema + "_previous";
        var webRole = schema + "_web";
        var workerRole = schema + "_worker";
        await using (var init = database.CreateCommand($"""
            CREATE SCHEMA {previousSchema};
            CREATE ROLE {webRole} NOLOGIN;
            CREATE ROLE {workerRole} NOLOGIN;
            """))
            await init.ExecuteNonQueryAsync();

        try
        {
            var previousSettings = new NpgsqlConnectionStringBuilder(database.ConnectionString) { SearchPath = previousSchema };
            await using var owner = NpgsqlDataSource.Create(previousSettings.ConnectionString);
            var migrations = Directory.EnumerateFiles(AppContext.BaseDirectory, "*.sql").Order(StringComparer.Ordinal).ToArray();
            foreach (var path in migrations.Where(path => string.CompareOrdinal(Path.GetFileName(path)[..3], "011") < 0))
                await ApplyAsync(path);
            await using (var seed = owner.CreateCommand($"""
                INSERT INTO github_connection (connection_id, github_organization_id, installation_id, status, repository_access)
                SELECT connection_id, github_organization_id, installation_id, status, repository_access FROM {schema}.github_connection;
                INSERT INTO policy_version (policy_version_id, policy_id, version_number, requirements, approved_at)
                SELECT policy_version_id, policy_id, version_number, requirements, approved_at FROM {schema}.policy_version;
                INSERT INTO assessment_scope SELECT * FROM {schema}.assessment_scope;
                CALL grant_sc02_runtime('{webRole}', '{workerRole}');
                """))
                await seed.ExecuteNonQueryAsync();

            previousSettings.Options = $"-c role={webRole}";
            await using var web = NpgsqlDataSource.Create(previousSettings.ConnectionString);
            previousSettings.Options = $"-c role={workerRole}";
            await using var worker = NpgsqlDataSource.Create(previousSettings.ConnectionString);
            var admission = new Sc02AssessmentJobStore(web);
            using var github = new HttpClient(new BranchGitHub("main"));
            var runner = new Sc02JobRunner(new GitHubRepositoryReader(github));
            var browserResults = new Sc02AssessmentResultStore(web);
            var beforeJob = await PublishAsync();
            var before = (await browserResults.ReadAsync(beforeJob))!.Result!.Value;

            foreach (var path in migrations.Where(path => string.CompareOrdinal(Path.GetFileName(path)[..3], "011") >= 0))
                await ApplyAsync(path);
            await using (var grants = owner.CreateCommand($"CALL grant_sc02_runtime('{webRole}', '{workerRole}')"))
                await grants.ExecuteNonQueryAsync();

            var after = (await browserResults.ReadAsync(beforeJob))!.Result!.Value;
            Assert.True(JsonElement.DeepEquals(before, after));
            Assert.Empty(await new FindingStore(web).ReadListAsync(beforeJob, default));
            var historical = Assert.Single(await browserResults.ReadPublishedAsync(null, 1, default));
            Assert.Equal(beforeJob, historical.JobId);
            Assert.Null(historical.Change);
            Assert.Equal("Completed", (await browserResults.ReadAsync(await PublishAsync()))!.Status);

            async Task ApplyAsync(string path)
            {
                await using var migration = owner.CreateCommand(await File.ReadAllTextAsync(path));
                await migration.ExecuteNonQueryAsync();
            }
            async Task<Guid> PublishAsync()
            {
                var id = await AcceptJobAsync(admission, NewRequest());
                var leases = new Sc02AssessmentLeaseStore(worker);
                var lease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(id,
                    TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
                var result = Assert.IsType<Sc02LeasedRun>(await runner.RunLeasedAsync(leases, lease, "installation-token"));
                Assert.True(await runner.PublishAsync(new Sc02AssessmentResultStore(worker), lease, result));
                return id;
            }
        }
        finally
        {
            await using var cleanup = database.CreateCommand($"""
                DROP SCHEMA {previousSchema} CASCADE;
                DROP ROLE {webRole}, {workerRole};
                """);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task FindingFollowUpAndReverificationPreserveHistoryAndRespectCurrentAuthorization()
    {
        var organization = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var webRole = schema + "_web";
        var workerRole = schema + "_worker";
        await using (var setup = database.CreateCommand($"""
            CREATE ROLE {webRole} NOLOGIN;
            CREATE ROLE {workerRole} NOLOGIN;
            CALL grant_sc02_runtime('{webRole}', '{workerRole}');
            """))
            await setup.ExecuteNonQueryAsync();

        try
        {
            await using var web = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { Options = $"-c role={webRole}" }.ConnectionString);
            await using var workerDatabase = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { Options = $"-c role={workerRole}" }.ConnectionString);
            var findings = new FindingStore(web);
            var approved = 1;
            var branchAvailable = true;
            var github = new BranchGitHub("main")
            {
                BeforeRead = request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (!path.Contains("/branches/", StringComparison.Ordinal))
                        return Task.FromResult<HttpResponseMessage?>(null);
                    Assert.EndsWith(path.EndsWith("/protection", StringComparison.Ordinal) ? "/main/protection" : "/main", path);
                    if (!branchAvailable)
                        return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.NotFound));
                    var content = path switch
                    {
                        _ when path.Contains("/rules/branches/", StringComparison.Ordinal) => "[]",
                        _ when path.EndsWith("/protection", StringComparison.Ordinal) =>
                            JsonSerializer.Serialize(new { required_pull_request_reviews = new { required_approving_review_count = approved } }),
                        _ => """{"name":"main","protected":true}"""
                    };
                    return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new StringContent(content) });
                }
            };
            using var key = RSA.Create(2048);
            using var http = new HttpClient(github);
            var worker = new Sc02QueueProcessor(organization, new Sc02AccessStore(management),
                new Sc02AssessmentLeaseStore(workerDatabase), new Sc02AssessmentResultStore(workerDatabase),
                new Sc02JobRunner(new GitHubRepositoryReader(http)), new GitHubInstallationTokenIssuer(http, "test-id", key));
            var admission = new Sc02AssessmentJobStore(web);
            var baseline = await AcceptJobAsync(admission, NewRequest());
            Assert.True(await worker.RunNextAsync());
            var finding = Assert.Single(await findings.ReadListAsync(baseline, default));
            var original = Assert.Single((await findings.ReadAsync(finding.Id, default))!.Occurrences);

            var oauth = new LoginGitHub();
            using var backchannel = new HttpClient(oauth);
            await using var app = BuildBrowserApp(organization, scopeId, management, backchannel, web);
            await app.StartAsync();
            using var browser = MakeBrowser(new Uri(app.Urls.Single()));
            await SignInAsync(browser, oauth);

            var findingUrl = $"/organizations/{organization}/findings/{finding.Id}";
            var baselineUrl = $"/organizations/{organization}/assessments/{baseline}";
            var historyUrl = $"/organizations/{organization}/assessments";
            var page = await browser.GetStringAsync(findingUrl);
            var csrf = FormValue(page, "__RequestVerificationToken");
            using var assigned = await PostFormAsync(findingUrl, ("action", "Assign"), ("version", FormValue(page, "version")),
                ("assignee", requester.AccountId.ToString()));
            Assert.Equal(HttpStatusCode.Found, assigned.StatusCode);
            page = await browser.GetStringAsync(findingUrl);
            using var closedWithoutReason = await PostFormAsync(findingUrl, ("action", "Status"),
                ("version", FormValue(page, "version")), ("status", "AdministrativelyClosed"));
            Assert.Equal(HttpStatusCode.BadRequest, closedWithoutReason.StatusCode);
            using var waiting = await PostFormAsync(findingUrl, ("action", "Status"),
                ("version", FormValue(page, "version")), ("status", "AwaitingVerification"));
            Assert.Equal(HttpStatusCode.Found, waiting.StatusCode);
            Assert.Equal(1L, await CountJobsAsync());

            page = await browser.GetStringAsync(findingUrl);
            var openLink = Regex.Match(page, "href='([^']*/reverify[?][^']+)'");
            Assert.True(openLink.Success);
            var requestUrl = WebUtility.HtmlDecode(openLink.Groups[1].Value);
            var firstKey = FormValue(await browser.GetStringAsync(requestUrl), "requestKey");
            Assert.Equal(firstKey, FormValue(await browser.GetStringAsync(requestUrl), "requestKey"));
            var stale = await QueueAsync(firstKey);
            Assert.Equal(stale, await QueueAsync(firstKey));
            using var recovered = await browser.GetAsync(requestUrl);
            Assert.Equal($"/organizations/{organization}/assessments/{stale}", recovered.Headers.Location?.OriginalString);
            Assert.Equal(2L, await CountJobsAsync());

            using var comment = await PostFormAsync(findingUrl, ("action", "Comment"),
                ("version", FormValue(page, "version")), ("reason", "تمت المراجعة يدويًا"));
            Assert.Equal(HttpStatusCode.Found, comment.StatusCode);
            using var conflict = await PostFormAsync(findingUrl, ("action", "Status"),
                ("version", FormValue(page, "version")), ("status", "Open"));
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            github.DefaultBranch = "other";
            approved = 2;
            Assert.True(await worker.RunNextAsync());
            var staleComparison = Assert.Single(await findings.ReadComparisonsAsync(stale, default));
            Assert.Equal("Resolved", staleComparison.Outcome);
            Assert.Equal("FollowUpChanged", staleComparison.Reason);
            Assert.False(staleComparison.Applied);

            var alternativePolicy = Guid.NewGuid();
            await using (var seedPolicy = database.CreateCommand("""
                INSERT INTO policy_version (policy_version_id, policy_id, version_number, requirements)
                VALUES (@id, gen_random_uuid(), 1, '{"SC-02":{"requiredApprovals":1}}')
                """))
            {
                seedPolicy.Parameters.AddWithValue("id", alternativePolicy);
                await seedPolicy.ExecuteNonQueryAsync();
            }
            approved = 1;
            var alternativeKey = Guid.NewGuid().ToString();
            using var unknownPolicy = await PostFormAsync(baselineUrl + "/reverify", ("requestKey", alternativeKey),
                ("findingId", finding.Id.ToString()), ("policyVersionId", Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Conflict, unknownPolicy.StatusCode);
            using var anotherPolicy = await PostFormAsync(baselineUrl + "/reverify", ("requestKey", alternativeKey),
                ("findingId", finding.Id.ToString()), ("policyVersionId", alternativePolicy.ToString()));
            Assert.Equal(HttpStatusCode.Found, anotherPolicy.StatusCode);
            var alternativeJob = Guid.Parse(anotherPolicy.Headers.Location!.OriginalString.Split('/')[^1]);
            var queuedBasis = Assert.IsType<ReverificationBasis>(await findings.ReadBasisAsync(alternativeJob, default));
            Assert.Null(queuedBasis.OriginalObservation);
            using var originalWithSameKey = await PostFormAsync(baselineUrl + "/reverify", ("requestKey", alternativeKey),
                ("findingId", finding.Id.ToString()));
            Assert.Equal(HttpStatusCode.Conflict, originalWithSameKey.StatusCode);
            Assert.True(await worker.RunNextAsync());
            var alternative = (await new Sc02AssessmentResultStore(web).ReadAsync(alternativeJob))!.Result!.Value;
            Assert.Equal("Satisfied", alternative.GetProperty("verdict").GetString());
            Assert.Equal(1, alternative.GetProperty("required").GetInt32());
            var comparison = Assert.Single(await findings.ReadComparisonsAsync(alternativeJob, default));
            Assert.Equal("NonEquivalentAssessment", comparison.Reason);
            Assert.False(comparison.Applied);
            var basis = (await findings.ReadBasisAsync(alternativeJob, default))!;
            Assert.Equal(policyVersionId, basis.OriginalPolicyVersionId);
            Assert.Equal(alternativePolicy, basis.CurrentPolicyVersionId);
            var baselineData = Assert.IsType<JsonElement>(basis.OriginalObservation);
            Assert.Equal("SC-02", baselineData.GetProperty("check").GetString());
            Assert.Equal(2, baselineData.GetProperty("required").GetInt32());
            Assert.Equal(1, baselineData.GetProperty("observed").GetInt32());
            Assert.Equal("AwaitingVerification", (await findings.ReadAsync(finding.Id, default))!.Finding.Status);
            approved = 2;

            branchAvailable = false;
            var missing = await QueueAsync(Guid.NewGuid().ToString());
            Assert.True(await worker.RunNextAsync());
            var missingComparison = Assert.Single(await findings.ReadComparisonsAsync(missing, default));
            Assert.Equal("Inconclusive", missingComparison.Outcome);
            Assert.Null(missingComparison.EvidenceId);
            Assert.Equal("AwaitingVerification", (await findings.ReadAsync(finding.Id, default))!.Finding.Status);

            branchAvailable = true;
            var equivalentPolicy = Guid.NewGuid();
            await using (var sameRequirement = database.CreateCommand("""
                INSERT INTO policy_version (policy_version_id, policy_id, version_number, requirements)
                VALUES (@id, gen_random_uuid(), 1, '{"SC-02":{"requiredApprovals":2},"SC-03":{"blockForcePush":true}}')
                """))
            {
                sameRequirement.Parameters.AddWithValue("id", equivalentPolicy);
                await sameRequirement.ExecuteNonQueryAsync();
            }
            var resolved = await QueueAsync(Guid.NewGuid().ToString(), equivalentPolicy);
            await using (var fault = database.CreateCommand("""
                CREATE FUNCTION fail_comparison_for_test() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION USING MESSAGE = 'Injected comparison write failure'; END; $$;
                CREATE TRIGGER fail_comparison_for_test BEFORE UPDATE OF outcome ON reverification_finding
                FOR EACH ROW EXECUTE FUNCTION fail_comparison_for_test()
                """))
                await fault.ExecuteNonQueryAsync();
            var failed = await Assert.ThrowsAsync<PostgresException>(() => worker.RunNextAsync());
            Assert.Equal("Injected comparison write failure", failed.MessageText);
            Assert.Empty(await findings.ReadComparisonsAsync(resolved, default));
            Assert.Equal("AwaitingVerification", (await findings.ReadAsync(finding.Id, default))!.Finding.Status);
            await using (var recover = database.CreateCommand("""
                DROP TRIGGER fail_comparison_for_test ON reverification_finding;
                DROP FUNCTION fail_comparison_for_test();
                UPDATE work_job SET lease_until = clock_timestamp() - interval '1 second' WHERE job_id = @job
                """))
            {
                recover.Parameters.AddWithValue("job", resolved);
                await recover.ExecuteNonQueryAsync();
            }
            var priorReads = github.Paths.Count;
            Assert.True(await worker.RunNextAsync());
            Assert.Equal(priorReads, github.Paths.Count);
            await using (var savedState = database.CreateCommand("""
                SELECT (SELECT count(*) FROM job_attempt a WHERE a.job_id = r.job_id), checkpoint IS NULL
                FROM reverification r WHERE r.job_id = @job
                """))
            {
                savedState.Parameters.AddWithValue("job", resolved);
                await using var rows = await savedState.ExecuteReaderAsync();
                Assert.True(await rows.ReadAsync());
                Assert.Equal(2L, rows.GetInt64(0));
                Assert.True(rows.GetBoolean(1));
            }
            var resolution = Assert.Single(await findings.ReadComparisonsAsync(resolved, default));
            Assert.True(resolution.Applied);
            Assert.Equal("Resolved", resolution.Outcome);
            Assert.NotNull(resolution.EvidenceId);
            var detail = (await findings.ReadAsync(finding.Id, default))!;
            Assert.Equal("VerifiedResolved", detail.Finding.Status);
            Assert.Equal(requester.AccountId, detail.Finding.Assignee);
            Assert.Equal(original, Assert.Single(detail.Occurrences));
            Assert.Contains(detail.Events, item => item.Actor == requester.AccountId && item.Kind == "Comment");
            Assert.Contains(detail.Events, item => item.ReverificationJobId == resolved);
            var published = await browser.GetStringAsync($"/organizations/{organization}/assessments/{resolved}");
            Assert.Contains($"id='evidence-{resolution.EvidenceId}'", published);
            Assert.Contains("ثبت زوال المخالفة", published);
            Assert.Contains("refs/heads/main", published);
            Assert.Contains($"id='evidence-{original.EvidenceId}'", await browser.GetStringAsync(baselineUrl));

            await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
            Assert.Contains("زالت بالتحقق", await browser.GetStringAsync(findingUrl));
            var history = await browser.GetStringAsync(historyUrl);
            string Entry(Guid job) => Assert.Single(Regex.Matches(history, "<article>.*?</article>", RegexOptions.Singleline)
                .Select(match => match.Value), entry => entry.Contains($"href='{historyUrl}/{job}'", StringComparison.Ordinal));
            Assert.Contains("سُجلت مخالفة جديدة", Entry(baseline));
            var originalLink = Regex.Match(Entry(baseline), "href='([^']+#evidence-[^']+)'").Groups[1].Value;
            Assert.Equal($"{baselineUrl}#evidence-{original.EvidenceId}", originalLink);
            Assert.Contains($"id='evidence-{original.EvidenceId}'", await browser.GetStringAsync(originalLink));
            Assert.Contains("تغيّرت المتابعة", Entry(stale));
            Assert.DoesNotContain("ثبت زوال المخالفة", Entry(stale));
            Assert.Contains("نسخة سياسة مختلفة", Entry(alternativeJob));
            Assert.Contains("اختلف شرط المقارنة", Entry(alternativeJob));
            Assert.DoesNotContain("ثبت زوال المخالفة", Entry(alternativeJob));
            var changedPolicy = await browser.GetStringAsync($"{historyUrl}/{alternativeJob}");
            Assert.Contains("في التقييم الأصلي · الحد المطلوب 2 · العدد المثبت 1", changedPolicy);
            Assert.Contains("في هذا التقييم · الحد المطلوب 1 · العدد المثبت 1", changedPolicy);
            Assert.Contains("الدليل غير كافٍ", Entry(missing));
            Assert.DoesNotContain("ثبت زوال المخالفة", Entry(missing));
            var missed = await browser.GetStringAsync($"{historyUrl}/{missing}#evidence");
            Assert.Contains("تعذرت قراءة الفرع المحدد في التقييم الأصلي", missed);
            Assert.Contains("رُفضت القراءة", missed);
            Assert.Contains("ثبت زوال المخالفة", Entry(resolved));
            Assert.Contains("نسخة سياسة مختلفة", Entry(resolved));
            Assert.Contains($"{historyUrl}/{resolved}#evidence-{resolution.EvidenceId}", Entry(resolved));
            Assert.Contains("في التقييم الأصلي · الحد المطلوب 2 · العدد المثبت 1", published);
            Assert.Contains("في هذا التقييم · الحد المطلوب 2 · العدد المثبت 2", published);
            using var forbidden = await PostFormAsync(baselineUrl + "/reverify", ("requestKey", Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var wrongOrganization = await browser.GetAsync($"/organizations/{Guid.NewGuid()}/findings/{finding.Id}");
            Assert.Equal(HttpStatusCode.NotFound, wrongOrganization.StatusCode);

            async Task<HttpResponseMessage> PostFormAsync(string url, params (string Name, string Value)[] fields)
            {
                var body = fields.ToDictionary(field => field.Name, field => field.Value);
                body.Add("__RequestVerificationToken", csrf);
                using var content = new FormUrlEncodedContent(body);
                return await browser.PostAsync(url, content);
            }

            async Task<Guid> QueueAsync(string requestKey, Guid? policy = null)
            {
                var fields = new List<(string Name, string Value)> { ("requestKey", requestKey), ("findingId", finding.Id.ToString()) };
                if (policy is { } selected)
                    fields.Add(("policyVersionId", selected.ToString()));
                using var response = await PostFormAsync(baselineUrl + "/reverify", fields.ToArray());
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
                return Guid.Parse(response.Headers.Location!.OriginalString.Split('/')[^1]);
            }
        }
        finally
        {
            await using var cleanup = database.CreateCommand($"""
                DROP OWNED BY {webRole}, {workerRole};
                DROP ROLE {webRole}, {workerRole};
                """);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task ApprovedRepairPlanIsBoundToItsAssessmentAndReverifiedFromFreshGitHubEvidence()
    {
        var organization = Guid.NewGuid();
        var bypassScope = Guid.NewGuid();
        await using var management = await SetupManagementAsync(organization);
        var webRole = schema + "_web";
        var workerRole = schema + "_worker";
        await using (var seed = database.CreateCommand($$"""
            UPDATE policy_version SET requirements = '{"SC-03":{"blockForcePush":true},"SC-10":{"approvedBypassActors":[]} }';
            UPDATE assessment_scope SET selection = selection || '{"checkId":"SC-03"}';
            INSERT INTO assessment_scope (scope_id, connection_id, policy_version_id, name, selection)
            SELECT '{{bypassScope}}', connection_id, policy_version_id, 'SC-10 planning', selection || '{"checkId":"SC-10"}'
            FROM assessment_scope WHERE scope_id = '{{scopeId}}';
            CREATE ROLE {{webRole}} NOLOGIN;
            CREATE ROLE {{workerRole}} NOLOGIN;
            CALL grant_sc02_runtime('{{webRole}}', '{{workerRole}}');
            """))
            await seed.ExecuteNonQueryAsync();
        try
        {
            await using var web = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { Options = $"-c role={webRole}" }.ConnectionString);
            await using var workerDatabase = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
                { Options = $"-c role={workerRole}" }.ConnectionString);
            var appliedManually = false;
            var exposeBypassList = true;
            var teamBypass = false;
            var bypassTeamId = 42;
            var handler = new BranchGitHub("main")
            {
                BeforeRead = request =>
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/protection", StringComparison.Ordinal))
                        return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.NotFound));
                    var payload = path switch
                    {
                        "/repos/example-org/example-repo" =>
                            """{"id":9000000123,"owner":{"id":7000000042},"default_branch":"main","archived":false,"disabled":false}""",
                        _ when path.EndsWith("/rules/branches/main", StringComparison.Ordinal) => appliedManually
                            ? """[{"type":"non_fast_forward","ruleset_id":7,"ruleset_source_type":"Repository","ruleset_source":"example-org/example-repo"}]""" : "[]",
                        _ when path.EndsWith("/branches/main", StringComparison.Ordinal) => appliedManually
                            ? """{"name":"main","protected":true,"protection":{"enabled":false}}"""
                            : """{"name":"main","protected":false,"protection":{"enabled":false}}""",
                        _ when path.EndsWith("/rulesets/7", StringComparison.Ordinal) =>
                            """{"id":7,"source_type":"Repository","source":"example-org/example-repo","target":"branch","enforcement":"active","conditions":{"ref_name":{"include":["refs/heads/main"],"exclude":[]}},"rules":[{"type":"non_fast_forward"}]"""
                            + (teamBypass ? $$""","bypass_actors":[{"actor_type":"Team","actor_id":{{bypassTeamId}},"bypass_mode":"always"}]"""
                                : exposeBypassList ? ""","bypass_actors":[]""" : "") + "}",
                        _ when path == $"/organizations/7000000042/team/{bypassTeamId}" =>
                            $$"""{"id":{{bypassTeamId}},"organization":{"id":7000000042} }""",
                        _ when path == $"/organizations/7000000042/team/{bypassTeamId}/memberships/teammate" => """{"role":"member","state":"active"}""",
                        _ when path.EndsWith("/collaborators/example/permission", StringComparison.Ordinal) =>
                            """{"permission":"write","role_name":"write","user":{"id":81,"login":"example"}}""",
                        _ when path.EndsWith("/collaborators/teammate/permission", StringComparison.Ordinal) =>
                            """{"permission":"write","role_name":"write","user":{"id":82,"login":"teammate"}}""",
                        _ => null
                    };
                    if (path == $"/organizations/7000000042/team/{bypassTeamId}/memberships/example")
                        return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.NotFound));
                    return Task.FromResult(payload is null ? null : new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent(payload) });
                }
            };
            using var key = RSA.Create(2048);
            using var github = new HttpClient(handler);
            var access = new Sc02AccessStore(management);
            var worker = new Sc02QueueProcessor(organization, access, new Sc02AssessmentLeaseStore(workerDatabase),
                new Sc02AssessmentResultStore(workerDatabase), new Sc02JobRunner(new GitHubRepositoryReader(github)),
                new GitHubInstallationTokenIssuer(github, "test-id", key));

            var admission = new Sc02AssessmentJobStore(web);
            var baseline = await AcceptJobAsync(admission, NewRequest());
            Assert.True(await worker.RunNextAsync());
            var unrelatedBaseline = await AcceptJobAsync(admission, NewRequest());
            Assert.True(await worker.RunNextAsync());
            var findings = new FindingStore(web);
            var finding = Assert.Single(await findings.ReadListAsync(baseline, default));
            var plans = new RepairPlanStore(web);
            var oauth = new LoginGitHub();
            using var backchannel = new HttpClient(oauth);
            await using var app = BuildBrowserApp(organization, scopeId, management, backchannel, web);
            app.Services.GetRequiredService<IOptionsMonitor<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
                .Get(nameof(GitHubDirectory)).HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = new DirectoryGitHub());
            await app.StartAsync();
            using var browser = MakeBrowser(new Uri(app.Urls.Single()));
            await SignInAsync(browser, oauth);

            var path = $"/organizations/{organization}/assessments/{baseline}";
            var csrf = FormValue(await browser.GetStringAsync("/"), "__RequestVerificationToken");
            const string specification = """
                {"goals":[{"userId":81,"login":"example","operation":"FastForward","allow":true},
                          {"userId":81,"login":"example","operation":"ForcePush","allow":false}],
                 "allowNewRuleset":true,"editableRulesetIds":[],"allowRequirePullRequest":true,
                 "allowBlockForcePush":true,"maxWrites":2,"maxCandidates":30,"maxSeconds":5}
                """;
            using var forbidden = await PostAsync(path + "/repair/objectives", ("previousRevision", "0"), ("specification", specification));
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            await ChangeRoleAsync(management, requester.MembershipId, "Admin");
            var editor = await browser.GetStringAsync(path + "/repair");
            Assert.Contains("name='ForcePush-False'", editor);
            Assert.Contains("name='DeleteBranch-True'", editor);
            Assert.Contains("name='reviews-10'>", editor);
            Assert.Contains("name='blockDeletion'>", editor);
            using var approved = await PostAsync(path + "/repair/objectives", ("previousRevision", "0"),
                ("FastForward-True", "example"), ("policyActors", "example"), ("newGroup", "on"),
                ("requirePr", "on"), ("legacyOne", "on"), ("block", "on"), ("writes", "2"), ("candidates", "30"), ("seconds", "5"));
            Assert.Equal(HttpStatusCode.Found, approved.StatusCode);
            using var stale = await PostAsync(path + "/repair/objectives", ("previousRevision", "0"), ("specification", specification));
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            var objective = Assert.Single(await plans.ReadObjectivesAsync(baseline, default));
            Assert.Equal(requester.AccountId, objective.ApprovedBy);
            Assert.Null(objective.Specification.AllowedPullRequestApprovals);
            Assert.False(objective.Specification.AllowBlockDeletion);
            Assert.False(objective.Specification.AllowLowerToSelectedThresholds);
            Assert.Contains("name='legacyOne' checked", await browser.GetStringAsync(path + "/repair"));

            await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
            var keyValue = Guid.NewGuid().ToString();
            using var accepted = await PostAsync(path + "/repair", ("requestKey", keyValue), ("objectivesId", objective.Id.ToString()));
            using var replay = await PostAsync(path + "/repair", ("requestKey", keyValue), ("objectivesId", objective.Id.ToString()));
            Assert.Equal(HttpStatusCode.Found, accepted.StatusCode);
            Assert.Equal(accepted.Headers.Location, replay.Headers.Location);
            Assert.Equal(3L, await CountJobsAsync());
            var planUrl = accepted.Headers.Location!.OriginalString;
            var planId = Guid.Parse(planUrl.Split('/')[^1]);
            var pinned = await new RepairPlanStore(workerDatabase).ReadBasisAsync(planId, default);
            Assert.Equal(new RepairBranchPolicy(ForceBlock: true), pinned!.Policy);
            Assert.True(await worker.RunNextAsync());
            var plan = (await plans.ReadAsync(planId, default))!.Result!.Value;
            Assert.Equal("Repaired", plan.GetProperty("status").GetString());
            var edit = Assert.Single(plan.GetProperty("edits").EnumerateArray());
            Assert.True(edit.GetProperty("addForcePushBlock").GetBoolean());
            Assert.False(edit.GetProperty("addPullRequestWithOneApproval").GetBoolean());
            Assert.Equal(1, plan.GetProperty("cost").GetProperty("writes").GetInt32());
            Assert.Contains("خطة مقترحة", await browser.GetStringAsync(planUrl));

            using var mismatched = await PostAsync($"/organizations/{organization}/assessments/{unrelatedBaseline}/reverify",
                ("requestKey", Guid.NewGuid().ToString()), ("repairPlanId", planId.ToString()));
            Assert.Equal(HttpStatusCode.Conflict, mismatched.StatusCode);
            Assert.Equal(3L, await CountJobsAsync());

            var before = await VerifyAsync();
            Assert.True(before.GetProperty("goals")[1].GetProperty("allowed").GetBoolean());
            Assert.Equal("Open", (await findings.ReadAsync(finding.Id, default))!.Finding.Status);
            appliedManually = true;
            var after = await VerifyAsync();
            Assert.True(after.GetProperty("goals")[0].GetProperty("allowed").GetBoolean());
            Assert.False(after.GetProperty("goals")[1].GetProperty("allowed").GetBoolean());
            Assert.Equal("VerifiedResolved", (await findings.ReadAsync(finding.Id, default))!.Finding.Status);

            exposeBypassList = false;
            var unknown = await VerifyAsync();
            Assert.Equal(JsonValueKind.Null, unknown.GetProperty("goals")[1].GetProperty("allowed").ValueKind);
            Assert.True(JsonElement.DeepEquals(plan, (await plans.ReadAsync(planId, default))!.Result!.Value));

            teamBypass = true;
            var nextBaseline = await AcceptJobAsync(admission, NewRequest());
            Assert.True(await worker.RunNextAsync());
            var teamPath = $"/organizations/{organization}/assessments/{nextBaseline}/repair";
            await ChangeRoleAsync(management, requester.MembershipId, "Admin");
            var teamGoals = specification.Replace(
                "\"userId\":81,\"login\":\"example\",\"operation\":\"FastForward\",\"allow\":true",
                "\"userId\":82,\"login\":\"teammate\",\"operation\":\"ForcePush\",\"allow\":true", StringComparison.Ordinal);
            using var teamApproved = await PostAsync(teamPath + "/objectives", ("previousRevision", "1"), ("specification", teamGoals));
            Assert.Equal(HttpStatusCode.Found, teamApproved.StatusCode);
            var teamVersion = (await plans.ReadObjectivesAsync(nextBaseline, default)).First();
            using var teamAccepted = await PostAsync(teamPath, ("requestKey", Guid.NewGuid().ToString()),
                ("objectivesId", teamVersion.Id.ToString()));
            Assert.Equal(HttpStatusCode.Found, teamAccepted.StatusCode);
            Assert.True(await worker.RunNextAsync());
            var teamPlanId = Guid.Parse(teamAccepted.Headers.Location!.OriginalString.Split('/')[^1]);
            var teamPlan = (await plans.ReadAsync(teamPlanId, default))!.Result!.Value;
            Assert.Equal("AlreadySatisfied", teamPlan.GetProperty("status").GetString());
            Assert.True(teamPlan.GetProperty("before")[0].GetProperty("allowed").GetBoolean());
            Assert.False(teamPlan.GetProperty("before")[1].GetProperty("allowed").GetBoolean());
            Assert.Contains(teamPlan.GetProperty("reads").EnumerateArray(),
                read => read.GetProperty("source").GetString() == "TeamMembership" && read.GetProperty("httpStatus").GetInt32() == 404);

            using var toCancel = await PostAsync(teamPath, ("requestKey", Guid.NewGuid().ToString()),
                ("objectivesId", teamVersion.Id.ToString()));
            Assert.Equal(HttpStatusCode.Found, toCancel.StatusCode);
            var cancelledId = Guid.Parse(toCancel.Headers.Location!.OriginalString.Split('/')[^1]);
            await ChangeRoleAsync(management, requester.MembershipId, "Reviewer");
            var priorReads = handler.Paths.Count;
            Assert.True(await worker.RunNextAsync());
            Assert.Equal(priorReads, handler.Paths.Count);
            var cancelled = (await plans.ReadAsync(cancelledId, default))!;
            Assert.Equal("Cancelled", cancelled.Status);
            Assert.Null(cancelled.Result);
            Assert.Contains(teamAccepted.Headers.Location!.OriginalString, await browser.GetStringAsync(teamPath));

            await ChangeRoleAsync(management, requester.MembershipId, "Admin");
            const string removeException = """
                {"goals":[{"userId":81,"login":"example","operation":"ForcePush","allow":false},
                          {"userId":82,"login":"teammate","operation":"ForcePush","allow":false}],
                 "allowNewRuleset":false,"editableRulesetIds":[7],"allowRequirePullRequest":false,
                 "allowBlockForcePush":false,"removableBypassTeamIds":[42],
                 "maxWrites":1,"maxCandidates":30,"maxSeconds":5}
                """;
            using var removalApproved = await PostAsync(teamPath + "/objectives", ("previousRevision", "2"),
                ("specification", removeException));
            Assert.Equal(HttpStatusCode.Found, removalApproved.StatusCode);
            var removalVersion = (await plans.ReadObjectivesAsync(nextBaseline, default)).First();
            using var removalAccepted = await PostAsync(teamPath, ("requestKey", Guid.NewGuid().ToString()),
                ("objectivesId", removalVersion.Id.ToString()));
            Assert.Equal(HttpStatusCode.Found, removalAccepted.StatusCode);
            Assert.True(await worker.RunNextAsync());
            var removalUrl = removalAccepted.Headers.Location!.OriginalString;
            var removalId = Guid.Parse(removalUrl.Split('/')[^1]);
            var removalPlan = (await plans.ReadAsync(removalId, default))!.Result!.Value;
            Assert.Equal("Repaired", removalPlan.GetProperty("status").GetString());
            var removalEdit = Assert.Single(removalPlan.GetProperty("edits").EnumerateArray());
            Assert.Equal(42, Assert.Single(removalEdit.GetProperty("removeAlwaysBypassTeamIds").EnumerateArray()).GetInt64());
            var bypass = Assert.Single(removalPlan.GetProperty("before")[1].GetProperty("sources").EnumerateArray());
            Assert.Equal("AlwaysBypass", bypass.GetProperty("reason").GetString());
            Assert.Contains("حذف الاستثناء الدائم", await browser.GetStringAsync(removalUrl));

            teamBypass = false;
            exposeBypassList = true;
            using var removalVerified = await PostAsync(teamPath[..^"/repair".Length] + "/reverify",
                ("requestKey", Guid.NewGuid().ToString()), ("repairPlanId", removalId.ToString()));
            Assert.Equal(HttpStatusCode.Found, removalVerified.StatusCode);
            Assert.True(await worker.RunNextAsync());
            var verificationId = Guid.Parse(removalVerified.Headers.Location!.OriginalString.Split('/')[^1]);
            var verification = (await new Sc02AssessmentResultStore(web).ReadAsync(verificationId))!.Result!.Value;
            var verifiedGoals = Assert.Single(verification.GetProperty("evidence").EnumerateArray(),
                item => item.GetProperty("source").GetString() == "RepairGoals").GetProperty("fields").GetProperty("goals");
            Assert.All(verifiedGoals.EnumerateArray(), goal => Assert.False(goal.GetProperty("allowed").GetBoolean()));
            Assert.True(JsonElement.DeepEquals(removalPlan, (await plans.ReadAsync(removalId, default))!.Result!.Value));

            teamBypass = true;
            var currentAdmin = (await access.GetMembershipAsync(organization, requester.AccountId, default))!.Requester;
            var bypassBaseline = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(
                currentAdmin, NewRequest() with { ScopeId = bypassScope })).JobId;
            Assert.True(await worker.RunNextAsync());
            var storedBypass = (await new Sc02AssessmentResultStore(web).ReadAsync(bypassBaseline))!.Result!.Value;
            Assert.Equal("Violated", storedBypass.GetProperty("verdict").GetString());
            var bypassPath = $"/organizations/{organization}/assessments/{bypassBaseline}/repair";
            var matching = await RequestBypassPlanAsync();
            Assert.Equal("Repaired", matching.GetProperty("status").GetString());
            var bypassEdit = Assert.Single(matching.GetProperty("edits").EnumerateArray());
            Assert.Equal(42, Assert.Single(bypassEdit.GetProperty("removeAlwaysBypassTeamIds").EnumerateArray()).GetInt64());

            bypassTeamId = 43;
            var changed = await RequestBypassPlanAsync();
            Assert.Equal("Incomplete", changed.GetProperty("status").GetString());
            Assert.Equal("AssessmentEvidenceChanged", changed.GetProperty("reason").GetString());
            Assert.Empty(changed.GetProperty("edits").EnumerateArray());

            var changedBaseline = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(
                currentAdmin, NewRequest() with { ScopeId = bypassScope })).JobId;
            Assert.True(await worker.RunNextAsync());
            var comparison = await browser.GetStringAsync($"/organizations/{organization}/assessments/{bypassBaseline}/compare?other={changedBaseline}");
            Assert.Contains("اختلفت القراءة أو الحكم ضمن الشرط نفسه", comparison);

            teamBypass = false;
            exposeBypassList = false;
            var incompleteBaseline = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(
                currentAdmin, NewRequest() with { ScopeId = bypassScope })).JobId;
            Assert.True(await worker.RunNextAsync());
            Assert.Equal("Partial", (await new Sc02AssessmentResultStore(web).ReadAsync(incompleteBaseline))!.Status);
            teamBypass = true;
            bypassTeamId = 42;
            bypassPath = $"/organizations/{organization}/assessments/{incompleteBaseline}/repair";
            var incomplete = await RequestBypassPlanAsync();
            Assert.Equal("Incomplete", incomplete.GetProperty("status").GetString());
            Assert.Equal("AssessmentBypassEvidenceIncomplete", incomplete.GetProperty("reason").GetString());
            Assert.Empty(incomplete.GetProperty("edits").EnumerateArray());

            var bypassAssessmentPath = $"/organizations/{organization}/assessments/{bypassBaseline}";
            var reportHtml = WebUtility.HtmlDecode(await browser.GetStringAsync(bypassAssessmentPath + "/report"));
            Assert.Contains("قرار مالك قاعدة الاستثناء", reportHtml);
            Assert.Contains("Team 42", reportHtml);
            Assert.Contains("#evidence-", reportHtml);
            bypassPath = bypassAssessmentPath + "/repair";
            var failedPlan = await EnqueueBypassPlanAsync();
            var retriedPlan = await FailAndRetryAsync(failedPlan);
            Assert.Equal("Failed", (await plans.ReadAsync(failedPlan, default))!.Status);
            Assert.True(await worker.RunNextAsync());
            var retried = (await plans.ReadAsync(retriedPlan, default))!;
            Assert.Equal(bypassBaseline, retried.BaselineJobId);
            Assert.Equal(removalVersion.Id, retried.ObjectiveVersionId);
            Assert.Equal("Repaired", retried.Result!.Value.GetProperty("status").GetString());

            using var requestVerification = await PostAsync(bypassAssessmentPath + "/reverify",
                ("requestKey", Guid.NewGuid().ToString()), ("repairPlanId", retriedPlan.ToString()));
            Assert.Equal(HttpStatusCode.Found, requestVerification.StatusCode);
            var failedVerification = Guid.Parse(requestVerification.Headers.Location!.OriginalString.Split('/')[^1]);
            var retriedVerification = await FailAndRetryAsync(failedVerification);
            Assert.Equal(retriedPlan, (await findings.ReadBasisAsync(retriedVerification, default))!.RepairPlanId);
            teamBypass = false;
            exposeBypassList = true;
            Assert.True(await worker.RunNextAsync());
            var assessmentResults = new Sc02AssessmentResultStore(web);
            Assert.Equal("Failed", (await assessmentResults.ReadAsync(failedVerification))!.Status);
            var confirmed = (await assessmentResults.ReadAsync(retriedVerification))!.Result!.Value;
            Assert.Equal("Satisfied", confirmed.GetProperty("verdict").GetString());
            Assert.Equal("VerifiedResolved", Assert.Single(await findings.ReadListAsync(bypassBaseline, default)).Status);

            async Task<Guid> FailAndRetryAsync(Guid failed)
            {
                var leases = new Sc02AssessmentLeaseStore(workerDatabase);
                var activeLease = Assert.IsType<AssessmentJobLease>(await leases.TryClaimAuthorizedAsync(failed,
                    TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)));
                Assert.True(await leases.RecordFailureAsync(activeLease, "FixtureReadFailure", null));
                using var response = await PostAsync($"/organizations/{organization}/jobs/{failed}/retry",
                    ("requestKey", Guid.NewGuid().ToString()));
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
                return Guid.Parse(response.Headers.Location!.OriginalString.Split('/')[^1]);
            }

            async Task<JsonElement> RequestBypassPlanAsync()
            {
                var id = await EnqueueBypassPlanAsync();
                Assert.True(await worker.RunNextAsync());
                return (await plans.ReadAsync(id, default))!.Result!.Value;
            }

            async Task<Guid> EnqueueBypassPlanAsync()
            {
                using var response = await PostAsync(bypassPath, ("requestKey", Guid.NewGuid().ToString()),
                    ("objectivesId", removalVersion.Id.ToString()));
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
                return Guid.Parse(response.Headers.Location!.OriginalString.Split('/')[^1]);
            }

            async Task<JsonElement> VerifyAsync()
            {
                using var response = await PostAsync(path + "/reverify", ("requestKey", Guid.NewGuid().ToString()),
                    ("repairPlanId", planId.ToString()));
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
                var job = Guid.Parse(response.Headers.Location!.OriginalString.Split('/')[^1]);
                Assert.True(await worker.RunNextAsync());
                var result = (await new Sc02AssessmentResultStore(web).ReadAsync(job))!.Result!.Value;
                Assert.Equal(planId, (await findings.ReadBasisAsync(job, default))!.RepairPlanId);
                return Assert.Single(result.GetProperty("evidence").EnumerateArray(),
                    item => item.GetProperty("source").GetString() == "RepairGoals").GetProperty("fields");
            }

            async Task<HttpResponseMessage> PostAsync(string url, params (string Name, string Value)[] values)
            {
                var payload = values.ToDictionary(value => value.Name, value => value.Value);
                payload.Add("__RequestVerificationToken", csrf);
                using var body = new FormUrlEncodedContent(payload);
                return await browser.PostAsync(url, body);
            }
        }
        finally
        {
            await using var cleanup = database.CreateCommand($"""
                DROP OWNED BY {webRole}, {workerRole};
                DROP ROLE {webRole}, {workerRole};
                """);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task ExistingReviewRuleIsTightenedAndGoalsAreReverifiedFromNewEvidence()
    {
        var org = Guid.NewGuid();
        await using var management = await SetupManagementAsync(org);
        var deletionScope = Guid.NewGuid();
        await using (var policy = database.CreateCommand($$$"""
            UPDATE policy_version SET requirements='{"SC-02":{"requiredApprovals":1},"SC-04":{"blockBranchDeletion":true}}';
            INSERT INTO assessment_scope (scope_id, connection_id, policy_version_id, name, selection)
            SELECT '{{{deletionScope}}}', connection_id, policy_version_id, 'Deletion planning', selection || '{"checkId":"SC-04"}'
            FROM assessment_scope WHERE scope_id = '{{{scopeId}}}'
            """))
            await policy.ExecuteNonQueryAsync();
        var reviews = 0;
        var deletionBlocked = false;
        var requiredReviewers = new List<object>();
        var handler = new BranchGitHub("main")
        {
            BeforeRead = request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/protection", StringComparison.Ordinal))
                    return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.NotFound));
                var parameters = new
                {
                    required_approving_review_count = reviews, required_reviewers = requiredReviewers,
                    require_code_owner_review = false, dismiss_stale_reviews_on_push = false,
                    required_review_thread_resolution = false, require_last_push_approval = false
                };
                var types = deletionBlocked ? new[] { "pull_request", "deletion" } : ["pull_request"];
                var rules = types.Select(type => new { type, parameters = type == "pull_request" ? parameters : null });
                object payload = path switch
                {
                    "/repos/example-org/example-repo" => new { id = 9000000123L, owner = new { id = 7000000042L },
                        default_branch = "main", archived = false, disabled = false, allow_merge_commit = true },
                    "/repos/example-org/example-repo/branches/main" => new { name = "main", @protected = true, protection = new { enabled = false } },
                    "/repos/example-org/example-repo/rules/branches/main" => rules.Select(rule => new { rule.type, ruleset_id = 7,
                        ruleset_source_type = "Repository", ruleset_source = "example-org/example-repo", rule.parameters }),
                    "/repos/example-org/example-repo/rulesets/7" => new { id = 7, source_type = "Repository", source = "example-org/example-repo",
                        target = "branch", enforcement = "active", rules,
                        bypass_actors = Array.Empty<object>(), conditions = new { ref_name = new { include = new[] { "refs/heads/main" }, exclude = Array.Empty<string>() } } },
                    "/repos/example-org/example-repo/collaborators/example/permission" =>
                        new { permission = "write", role_name = "write", user = new { id = 81, login = "example" } },
                    _ => throw new InvalidOperationException(path)
                };
                return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload)) });
            }
        };
        using var github = new HttpClient(handler);
        using var key = RSA.Create(2048);
        var access = new Sc02AccessStore(management);
        var results = new Sc02AssessmentResultStore(database);
        var worker = new Sc02QueueProcessor(org, access, new Sc02AssessmentLeaseStore(database), results,
            new Sc02JobRunner(new GitHubRepositoryReader(github)), new GitHubInstallationTokenIssuer(github, "test-id", key));
        var jobs = new Sc02AssessmentJobStore(database);
        var plans = new RepairPlanStore(database);
        var baseline = await AcceptJobAsync(jobs, NewRequest());
        Assert.True(await worker.RunNextAsync());
        // A classic 404 on a ruleset-protected branch leaves the assessment inconclusive at zero.
        Assert.Equal("Inconclusive", (await results.ReadAsync(baseline))!.Result!.Value.GetProperty("verdict").GetString());
        await ChangeRoleAsync(management, requester.MembershipId, "Admin");
        var objectives = new RepairObjectives([new(81, "example", "PullRequestApproved", true),
            new(81, "example", "PullRequestUnapproved", false)], false, [7], true, false, 1, 10, 5, [1]);
        Assert.True(await plans.ApproveObjectivesAsync(baseline, requester.AccountId, 0, objectives, default));
        var version = Assert.Single(await plans.ReadObjectivesAsync(baseline, default));
        await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
        var member = (await access.GetMembershipAsync(org, requester.AccountId, default))!.Requester;
        var plan = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedRepairAsync(member,
            new(Guid.NewGuid(), baseline, version.Id), connectionId, 7000000042L, default));
        Assert.True(await worker.RunNextAsync());
        var published = (await plans.ReadAsync(plan.JobId, default))!.Result!.Value;
        Assert.Equal("Repaired", published.GetProperty("status").GetString());
        var edit = Assert.Single(published.GetProperty("edits").EnumerateArray());
        Assert.Equal(7, edit.GetProperty("rulesetId").GetInt32());
        Assert.Equal(1, edit.GetProperty("setPullRequestApprovals").GetInt32());

        await VerifyAsync("Inconclusive", true);
        reviews = 1;
        await VerifyAsync("Satisfied", false);
        requiredReviewers.Add(new { file_patterns = new[] { "src/**" }, minimum_approvals = 1, reviewer = new { type = "Team", id = 42 } });
        await VerifyAsync("Satisfied", null);
        Assert.Equal("Inconclusive", (await results.ReadAsync(baseline))!.Result!.Value.GetProperty("verdict").GetString());
        Assert.True(JsonElement.DeepEquals(published, (await plans.ReadAsync(plan.JobId, default))!.Result!.Value));

        // A platform restriction already denies deletion of main. SC-04 still requires the explicit rule.
        requiredReviewers.Clear();
        var deletionBaseline = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedAsync(member,
            NewRequest() with { ScopeId = deletionScope })).JobId;
        Assert.True(await worker.RunNextAsync());
        var deletionObjectives = new RepairObjectives([new(81, "example", "DeleteBranch", false)], false, [7],
            false, false, 1, 10, 5, AllowBlockDeletion: true);
        await ChangeRoleAsync(management, requester.MembershipId, "Admin");
        Assert.True(await plans.ApproveObjectivesAsync(deletionBaseline, requester.AccountId, version.Revision, deletionObjectives, default));
        var deletionVersion = (await plans.ReadObjectivesAsync(deletionBaseline, default)).First();
        await ChangeRoleAsync(management, requester.MembershipId, "Evaluator");
        member = (await access.GetMembershipAsync(org, requester.AccountId, default))!.Requester;
        var deletionPlan = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedRepairAsync(member,
            new(Guid.NewGuid(), deletionBaseline, deletionVersion.Id), connectionId, 7000000042L, default));
        Assert.True(await worker.RunNextAsync());
        var proposed = (await plans.ReadAsync(deletionPlan.JobId, default))!.Result!.Value;
        Assert.Equal("ConfiguredDeletionRuleRequiredOnDefaultBranch", proposed.GetProperty("reason").GetString());
        Assert.True(Assert.Single(proposed.GetProperty("edits").EnumerateArray()).GetProperty("addDeletionBlock").GetBoolean());
        foreach (bool applied in new[] { false, true })
        {
            deletionBlocked = applied;
            var recheck = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedReverificationAsync(member,
                new(Guid.NewGuid(), deletionBaseline, null, RepairPlanId: deletionPlan.JobId), connectionId, 7000000042L, default));
            Assert.True(await worker.RunNextAsync());
            var fresh = (await results.ReadAsync(recheck.JobId))!.Result!.Value;
            Assert.Equal(applied ? "Satisfied" : "Violated", fresh.GetProperty("verdict").GetString());
            var reading = Assert.Single(fresh.GetProperty("evidence").EnumerateArray(),
                item => item.GetProperty("source").GetString() == "RepairGoals").GetProperty("fields");
            Assert.False(reading.GetProperty("goals")[0].GetProperty("allowed").GetBoolean());
        }

        async Task VerifyAsync(string verdict, bool? unreviewedMerge)
        {
            var job = Assert.IsType<AssessmentAdmission.Accepted>(await jobs.AcceptAuthorizedReverificationAsync(member,
                new(Guid.NewGuid(), baseline, null, RepairPlanId: plan.JobId), connectionId, 7000000042L, default));
            Assert.True(await worker.RunNextAsync());
            var result = (await results.ReadAsync(job.JobId))!.Result!.Value;
            Assert.Equal(verdict, result.GetProperty("verdict").GetString());
            var goals = Assert.Single(result.GetProperty("evidence").EnumerateArray(),
                item => item.GetProperty("source").GetString() == "RepairGoals").GetProperty("fields").GetProperty("goals");
            if (unreviewedMerge.HasValue)
            {
                Assert.True(goals[0].GetProperty("allowed").GetBoolean());
                Assert.Equal(unreviewedMerge.Value, goals[1].GetProperty("allowed").GetBoolean());
            }
            else
                Assert.All(goals.EnumerateArray(), goal => Assert.Equal(JsonValueKind.Null, goal.GetProperty("allowed").ValueKind));
        }
    }

    private sealed class BranchGitHub(string defaultBranch, Func<Task>? beforeBranchResponse = null,
        HttpStatusCode branchStatus = HttpStatusCode.OK, Func<Task>? beforeEvidenceResponse = null) : HttpMessageHandler
    {
        public string DefaultBranch { get; set; } = defaultBranch;
        public List<string> Paths { get; } = [];
        public int TokenRequests { get; private set; }
        public Func<int, HttpResponseMessage>? TokenResponse { get; init; }
        public Action<int, JsonElement>? ReadTokenPermissions { get; init; }
        public Func<HttpRequestMessage, Task<HttpResponseMessage?>>? BeforeRead { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string repositoryPath = "/repos/example-org/example-repo";
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/app/installations/987/access_tokens", path);
                using var requestBody = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal(9000000123, requestBody.RootElement.GetProperty("repository_ids")[0].GetInt64());
                var permissions = requestBody.RootElement.GetProperty("permissions");
                TokenRequests++;
                if (ReadTokenPermissions is { } verify)
                    verify(TokenRequests, permissions);
                else
                    Assert.All(permissions.EnumerateObject(), p => Assert.Equal("read", p.Value.GetString()));
                return TokenResponse?.Invoke(TokenRequests) ?? new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($$"""{"token":"test-installation-token-{{TokenRequests}}"}""")
                };
            }
            if (BeforeRead is not null && await BeforeRead(request) is { } response)
                return response;
            var encodedBranch = Uri.EscapeDataString(DefaultBranch);
            var evidence = path switch
            {
                var p when p == $"{repositoryPath}/rules/branches/{encodedBranch}" => """
                    [{"type":"pull_request","ruleset_id":7,"ruleset_source_type":"Repository",
                      "ruleset_source":"example-org/example-repo","parameters":{"required_approving_review_count":2}}]
                    """,
                var p when p == $"{repositoryPath}/branches/{encodedBranch}/protection" =>
                    """{"required_pull_request_reviews":{"required_approving_review_count":1}}""",
                _ => null
            };
            if (evidence is not null)
            {
                if (beforeEvidenceResponse is not null)
                    await beforeEvidenceResponse();
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(evidence) };
            }

            var isMetadata = path == repositoryPath;
            if (!isMetadata)
            {
                Assert.Equal(repositoryPath + "/branches/" + encodedBranch, path);
                if (beforeBranchResponse is not null)
                    await beforeBranchResponse();
            }

            var json = isMetadata
                ? $$"""{ "id": 9000000123, "owner": { "id": 7000000042 }, "default_branch": "{{DefaultBranch}}" }"""
                : $$"""{ "name": "{{DefaultBranch}}" }""";
            return new HttpResponseMessage(isMetadata ? HttpStatusCode.OK : branchStatus)
            {
                RequestMessage = request,
                Content = new StringContent(json)
            };
        }
    }

    private async Task<Guid> AcceptJobAsync(Sc02AssessmentJobStore admission, Sc02AssessmentRequest request)
    {
        var accepted = Assert.IsType<AssessmentAdmission.Accepted>(await admission.AcceptAuthorizedAsync(requester, request));
        return accepted.JobId;
    }

    public async Task InitializeAsync()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable)!);
        await using (var setup = NpgsqlDataSource.Create(settings.ConnectionString))
        await using (var create = setup.CreateCommand($"CREATE SCHEMA {schema}"))
            await create.ExecuteNonQueryAsync();

        settings.SearchPath = schema;
        database = NpgsqlDataSource.Create(settings.ConnectionString);
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.sql").Order(StringComparer.Ordinal))
        {
            var sql = await File.ReadAllTextAsync(path);
            await using var migration = database.CreateCommand(sql);
            await migration.ExecuteNonQueryAsync();
        }

        await using var seed = database.CreateCommand("""
            INSERT INTO github_connection VALUES (@connection, 7000000042, 987, 'Active', '[9000000123]');
            INSERT INTO policy_version (policy_version_id, policy_id, version_number, requirements)
                VALUES (@policy, @policy_id, 1, '{"SC-02":{"requiredApprovals":2}}');
            INSERT INTO assessment_scope (scope_id, connection_id, policy_version_id, name, selection)
                VALUES (@scope, @connection, @policy, 'Lab',
                    '{"checkId":"SC-02","branchMode":"Default","repositoryId":9000000123,"owner":"example-org","repository":"example-repo"}');
            """);
        seed.Parameters.AddWithValue("connection", connectionId);
        seed.Parameters.AddWithValue("policy", policyVersionId);
        seed.Parameters.AddWithValue("policy_id", Guid.NewGuid());
        seed.Parameters.AddWithValue("scope", scopeId);
        await seed.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (browserCertificate.IsValueCreated) browserCertificate.Value.Dispose();
        if (database is null)
            return;

        await using (database)
        await using (var drop = database.CreateCommand(managementSchema is null ? $"DROP SCHEMA {schema} CASCADE"
            : $"DROP SCHEMA {schema}, {managementSchema} CASCADE"))
            await drop.ExecuteNonQueryAsync();
    }

    private Sc02AssessmentRequest NewRequest() => new(Guid.NewGuid(), scopeId, 1);

    private async Task<long> CountJobsAsync()
    {
        await using var count = database.CreateCommand("SELECT count(*) FROM work_job");
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable)))
                Skip = $"Set {ConnectionEnvironmentVariable} to an isolated PostgreSQL test database.";
        }
    }

    private sealed class PostgresTheoryAttribute : TheoryAttribute
    {
        public PostgresTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable)))
                Skip = $"Set {ConnectionEnvironmentVariable} to an isolated PostgreSQL test database.";
        }
    }
}
