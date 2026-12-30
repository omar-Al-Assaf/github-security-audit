using System.Net;
using System.Text.Json;
using Npgsql;
using Vanta.GitHub;
using Vanta.Persistence;

namespace Vanta.Worker;

public sealed class Sc02QueueProcessor(Guid organizationId, Sc02AccessStore access, Sc02AssessmentLeaseStore leases,
    Sc02AssessmentResultStore results, Sc02JobRunner runner, GitHubInstallationTokenIssuer tokens,
    SemaphoreSlim? githubReads = null)
{
    private const string AuthorizationUnavailable = "AuthorizationUnavailable";

    public Task ImportLegacyGitHubCooldownsAsync(CancellationToken token = default) =>
        access.ImportLegacyGitHubCooldownsAsync(organizationId, tokens.AppIdentity, leases, token);

    public async Task<bool> RunNextAsync(CancellationToken cancellationToken = default)
    {
        if (githubReads is null)
            return await RunNextAsync(static () => { }, cancellationToken);

        // A plan frozen against stored evidence can run while another tenant owns the REST slot.
        if (!githubReads.Wait(0, cancellationToken))
        {
            if (await leases.FindNextQueuedAsync(cancellationToken, [0L]) is not null)
                return await RunNextAsync(static () => { }, cancellationToken, localOnly: true);
            await githubReads.WaitAsync(cancellationToken);
        }
        var collecting = true;
        try
        {
            return await RunNextAsync(ReleaseCollection, cancellationToken);
        }
        finally
        {
            ReleaseCollection();
        }

        void ReleaseCollection()
        {
            if (!collecting)
                return;
            collecting = false;
            githubReads.Release();
        }
    }

    private async Task<bool> RunNextAsync(Action releaseCollection, CancellationToken cancellationToken, bool localOnly = false)
    {
        if (!localOnly) await ImportLegacyGitHubCooldownsAsync(cancellationToken);
        await leases.SettleJobNotificationsAsync(cancellationToken);
        AssessmentRevocation? pending;
        try
        {
            pending = await access.FindPendingRevocationAsync(organizationId, cancellationToken);
        }
        catch (NpgsqlException ex) when (ex.IsTransient)
        {
            return false;
        }
        if (pending is not null)
        {
            await leases.ApplyRevocationAsync(pending, cancellationToken);
            try
            {
                await access.MarkRevocationAppliedAsync(organizationId, pending.Id, cancellationToken);
            }
            catch (NpgsqlException ex) when (ex.IsTransient)
            {
                // The local update is committed. A later poll can apply the request again safely.
                return false;
            }
        }

        await leases.RecoverExpiredAsync(cancellationToken);
        long[] blocked = localOnly ? [0L] : await access.ReadGitHubCooldownsAsync(tokens.AppIdentity, cancellationToken);

        QueuedAssessmentJob? job;
        while ((job = await leases.FindNextQueuedAsync(cancellationToken, blocked)) is not null)
        {
            var denial = await CheckAuthorityAsync(job, cancellationToken);
            if (denial is null)
                break;
            if (denial == AuthorizationUnavailable)
                await leases.DeferAuthorizationCheckAsync(job.JobId, cancellationToken);
            else
                await leases.CancelJobAsync(job.JobId, denial, cancellationToken);
        }
        if (job is null)
            return pending is not null;

        var lease = await leases.TryClaimAuthorizedAsync(job.JobId, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2), cancellationToken);
        if (lease is null)
            return false;

        var target = await leases.ReadLeasedTargetAsync(lease, cancellationToken);
        if (target is null)
            return false;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeLeft = lease.LeaseUntil - DateTime.UtcNow;
        if (timeLeft <= TimeSpan.Zero)
            return false;
        work.CancelAfter(timeLeft);
        try
        {
            var denial = await CheckAuthorityAsync(job, work.Token);
            if (denial is not null)
                return await SettleDenialAsync(lease, denial, work.Token);
            if (target.IsReverification && await results.ReadReverificationCheckpointAsync(lease, work.Token) is { } saved)
            {
                releaseCollection();
                return await PublishCheckpointAsync(job, lease, saved, work.Token);
            }
            var objectivesForPlan = target.IsRepairPlan
                ? await results.RepairPlans.ReadPlanObjectivesAsync(job.JobId, work.Token) : null;
            if (objectivesForPlan?.PolicyPlan is { } policy)
            {
                releaseCollection();
                var forecast = PolicyRepairPlanner.Plan(policy, work.Token);
                denial = await CheckAuthorityAsync(job, work.Token);
                return denial is null
                    ? await results.RepairPlans.PublishAsync(lease, JsonSerializer.SerializeToElement(forecast, JsonSerializerOptions.Web), work.Token)
                    : await SettleDenialAsync(lease, denial, work.Token);
            }
            // A malformed offline plan must never fall through to issuing a GitHub token.
            if ((target.IsRepairPlan && objectivesForPlan is null) || blocked.Contains(0L) || blocked.Contains(target.InstallationId))
                return await leases.RecordFailureAsync(lease, "RepairPlanInputsUnavailable", null, work.Token);
            Task<GitHubInstallationToken> IssueTokenAsync(CancellationToken ct, bool allowLabAdministration) =>
                tokens.GetTokenAsync(target.InstallationId, target.RepositoryId, ct, target.CheckId,
                    repairTeamMembership: target.IsRepairPlan || target.RepairPlanId.HasValue,
                    allowLabAdministration: allowLabAdministration);

            bool SameTarget(Sc02LeasedTarget? current) =>
                current?.InstallationId == target.InstallationId && current.RepositoryId == target.RepositoryId;

            var token = await IssueTokenAsync(work.Token, allowLabAdministration: true);
            denial = await CheckAuthorityAsync(job, work.Token);
            if (denial is not null)
                return await SettleDenialAsync(lease, denial, work.Token);
            var readSession = new GitHubReadSession(token.Value, async refreshToken =>
            {
                denial = await CheckAuthorityAsync(job, refreshToken);
                if (denial is not null || !SameTarget(await leases.ReadLeasedTargetAsync(lease, refreshToken)))
                    return null;
                var replacement = await IssueTokenAsync(refreshToken, token.HasLabAdministration);
                denial = await CheckAuthorityAsync(job, refreshToken);
                var verified = await leases.ReadLeasedTargetAsync(lease, refreshToken);
                return denial is null && SameTarget(verified) ? replacement.Value : null;
            });
            if (objectivesForPlan is not null)
                return await RunRepairPlanAsync(job, lease, target, objectivesForPlan, readSession, releaseCollection, work.Token, cancellationToken);
            var run = await runner.RunLeasedAsync(leases, lease, readSession, work.Token);
            var failure = run?.Result.Outcome switch
            {
                RepositoryReadResult.Rejected rejected => rejected,
                RepositoryReadResult.ApprovalCheckRun approvals => approvals.RetryableCoverageFailure,
                RepositoryReadResult.BranchRestrictionRun restriction => restriction.RetryableCoverageFailure,
                RepositoryReadResult.RulesetBypassRun bypass => bypass.RetryableCoverageFailure,
                RepositoryReadResult.CatalogRun catalog => catalog.RetryableCoverageFailure,
                _ => null
            };
            var retryAt = await PreserveGitHubCooldownAsync(lease, readSession.RateLimit ?? failure, target.InstallationId, cancellationToken);
            if (target.RepairPlanId is null || failure is not null)
                releaseCollection();
            denial ??= await CheckAuthorityAsync(job, work.Token);
            if (denial is not null)
                return await SettleDenialAsync(lease, denial, work.Token);
            if (run is null)
                return false;
            if ((target.IsReverification || target.InScopeRun)
                && run.Result.Outcome is RepositoryReadResult.Rejected unavailable
                && unavailable.Reason == RepositoryReadFailure.HttpError
                && unavailable.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                var pinned = target.PinnedBranch ?? (await leases.ReadLeasedTargetAsync(lease, work.Token))?.PinnedBranch;
                if (pinned is not null)
                {
                    var evidence = new Sc02Evidence("Branch", pinned,
                        JsonSerializer.SerializeToElement(new { PinnedBranch = pinned }), unavailable.Reason.ToString(),
                        run.CollectionFinishedAt, "Rejected", (int?)unavailable.StatusCode, "TargetUnavailable");
                    var incomplete = new Sc02Publication(target.PolicyVersionId, target.RepositoryId, target.OwnerId,
                        pinned, target.RequiredApprovals, null, "Inconclusive", "TargetUnavailable",
                        "The pinned target could not be read. No replacement branch was substituted.", false,
                        run.CollectionStartedAt, run.CollectionFinishedAt, [evidence], CheckId: target.CheckId, CatalogExpected: target.CatalogRequirement);
                    return await PublishAssessmentAsync(incomplete);
                }
            }
            if (failure is not null)
                return await leases.RecordFailureAsync(lease, failure.Reason.ToString(), retryAt, cancellationToken);

            if (Sc02JobRunner.BuildPublication(lease, run) is not { } publication)
                return false;
            if (target.RepairPlanId is { } plan)
            {
                var objectives = await results.RepairPlans.ReadPlanObjectivesAsync(plan, work.Token);
                var expected = await results.RepairPlans.ReadExpectedGoalsAsync(plan, work.Token);
                if (objectives is null || expected is null || target.PinnedBranch is null)
                    return await leases.RecordFailureAsync(lease, "RepairPlanInputsUnavailable", null, work.Token);
                var observed = await runner.ReadRepairModelAsync(target, objectives, readSession, work.Token);
                if (readSession.RateLimit is not null && retryAt is null)
                    await PreserveGitHubCooldownAsync(lease, readSession.RateLimit, target.InstallationId, cancellationToken);
                releaseCollection();
                var reads = Sc02JobRunner.ToAssessmentEvidence(observed.Reads, sourcePrefix: "Repair");
                var decisions = new Sc02Evidence("RepairGoals", $"repair-plan/{plan:D}",
                    JsonSerializer.SerializeToElement(new { RepairPlanId = plan,
                        ExpectedGoals = expected.Value, Goals = RepairPlanner.Evaluate(objectives, observed) }, JsonSerializerOptions.Web),
                    observed.Limitation, DateTime.UtcNow, observed.Limitation is null ? "Succeeded" : "Incomplete", null);
                publication = publication with
                {
                    CollectionFinishedAt = decisions.CollectedAt,
                    Evidence = publication.Evidence.Concat(reads).Append(decisions).ToArray()
                };
            }
            return await PublishAssessmentAsync(publication);

            async Task<bool> PublishAssessmentAsync(Sc02Publication result)
            {
                if (!target.IsReverification)
                    return await results.PublishAsync(lease, result, work.Token);
                return await results.SaveReverificationCheckpointAsync(lease, result, work.Token)
                    && await PublishCheckpointAsync(job, lease, result, work.Token);
            }
        }
        catch (GitHubInstallationTokenException ex)
        {
            var retryAt = await PreserveGitHubCooldownAsync(lease, ex.Failure, 0, cancellationToken);
            releaseCollection();
            var denial = await CheckAuthorityAsync(job, cancellationToken);
            if (denial is not null)
                return await SettleDenialAsync(lease, denial, cancellationToken);
            return await leases.RecordFailureAsync(lease, $"InstallationToken{ex.Failure.Reason}", retryAt, cancellationToken);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> RunRepairPlanAsync(QueuedAssessmentJob job, AssessmentJobLease lease, Sc02LeasedTarget target,
        RepairObjectives objectives, GitHubReadSession session, Action releaseCollection, CancellationToken token, CancellationToken cancellationToken)
    {
        var basis = await results.RepairPlans.ReadBasisAsync(job.JobId, token);
        if (basis is null || target.PinnedBranch is null)
            return await leases.RecordFailureAsync(lease, "RepairPlanInputsUnavailable", null, token);
        var observed = await runner.ReadRepairModelAsync(target, objectives, session, token);
        var retryAt = await PreserveGitHubCooldownAsync(lease, session.RateLimit ?? observed.Retry, target.InstallationId, cancellationToken);
        releaseCollection();
        var denial = await CheckAuthorityAsync(job, token);
        if (denial is not null)
            return await SettleDenialAsync(lease, denial, token);
        if (observed.Retry is { } transient)
            return await leases.RecordFailureAsync(lease, transient.Reason.ToString(), retryAt, token);
        var plan = RepairPlanner.Plan(target.PinnedBranch, objectives, observed, token, basis);
        denial = await CheckAuthorityAsync(job, token);
        if (denial is not null)
            return await SettleDenialAsync(lease, denial, token);
        return await results.RepairPlans.PublishAsync(lease, JsonSerializer.SerializeToElement(plan, JsonSerializerOptions.Web), token);
    }

    private async Task<bool> PublishCheckpointAsync(QueuedAssessmentJob job, AssessmentJobLease lease,
        Sc02Publication publication, CancellationToken token)
    {
        var denial = await CheckAuthorityAsync(job, token);
        return denial is null ? await results.PublishAsync(lease, publication, token)
            : await SettleDenialAsync(lease, denial, token);
    }

    private async Task<DateTime?> PreserveGitHubCooldownAsync(AssessmentJobLease lease, RepositoryReadResult.Rejected? failure,
        long installationId, CancellationToken cancellationToken)
    {
        DateTime? retryAt = failure switch
        {
            { Reason: RepositoryReadFailure.RateLimited, UsesFallbackDelay: true } =>
                DateTime.UtcNow.AddMinutes(lease.AttemptNumber == 1 ? 1 : 2),
            { Reason: RepositoryReadFailure.RateLimited, RetryNotBefore: { } notBefore } => notBefore.UtcDateTime,
            { Reason: RepositoryReadFailure.TransportError } => DateTime.UtcNow.AddSeconds(30),
            _ when (int?)failure?.StatusCode >= 500 => DateTime.UtcNow.AddSeconds(30),
            _ => null
        };
        if (failure?.Reason == RepositoryReadFailure.RateLimited && retryAt is { } until)
            await access.SaveGitHubCooldownAsync(tokens.AppIdentity, installationId, until, cancellationToken);

        return retryAt;
    }

    private async Task<string?> CheckAuthorityAsync(QueuedAssessmentJob job, CancellationToken token)
    {
        try
        {
            if (!await access.HasAssessmentAuthorityAsync(organizationId, job, token))
                return "AuthorizationRevoked";
            return await access.IsLinkedAsync(organizationId, job.ConnectionId, job.GitHubOwnerId, token)
                ? null : "GitHubConnectionUnavailable";
        }
        catch (NpgsqlException ex) when (ex.IsTransient)
        {
            return AuthorizationUnavailable;
        }
    }

    private Task<bool> SettleDenialAsync(AssessmentJobLease lease, string reason, CancellationToken token) =>
        reason == AuthorizationUnavailable
            ? leases.RecordFailureAsync(lease, reason, DateTime.UtcNow.AddSeconds(5), token)
            : leases.CancelJobAsync(lease.JobId, reason, token);
}
