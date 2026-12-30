using System.Text.Json;
using Vanta.GitHub;
using Vanta.Persistence;

namespace Vanta.Worker;

public sealed record Sc02PolicySnapshot(Guid VersionId, int? RequiredApprovals, string CheckId = "SC-02",
    JsonElement? ApprovedBypassActors = null, JsonElement? CatalogRequirement = null);

public sealed record Sc02Job(Guid JobId, GitHubRepositoryTarget Repository, string ResolvedBranchReference,
    Sc02PolicySnapshot Policy);

public sealed record Sc02JobResult(Guid JobId, Guid PolicyVersionId, RepositoryReadResult Outcome);

public sealed record Sc02LeasedRun(Sc02JobResult Result, DateTime CollectionStartedAt, DateTime CollectionFinishedAt);

public abstract record Sc02JobPreparation
{
    private Sc02JobPreparation() { }

    public sealed record Ready(Sc02Job Job) : Sc02JobPreparation;
    public sealed record TargetUnavailable(Guid PolicyVersionId, RepositoryReadResult.Rejected Failure) : Sc02JobPreparation;
    public sealed record LeaseUnavailable : Sc02JobPreparation;
}

public sealed class Sc02JobRunner(GitHubRepositoryReader reader)
{
    internal async Task<RepairModelRead> ReadRepairModelAsync(Sc02LeasedTarget target, RepairObjectives objectives,
        GitHubReadSession session, CancellationToken token)
    {
        var location = await LocateAsync(target, session, token);
        if (location is RepositoryReadResult.Rejected rejection)
            return new("RepositoryUnavailable", false, [], new Dictionary<long, bool>(), [], rejection);
        return await reader.ReadRepairModelAsync(((RepositoryReadResult.Located)location).Target,
            target.PinnedBranch!, objectives.Goals.Select(goal => (goal.UserId, goal.Login)),
            objectives.Goals.Any(goal => RepairObjectives.ReviewCount(goal.Operation) >= 0), session, token,
            verifyDeletion: objectives.Goals.Any(goal => goal.Operation == "DeleteBranch"));
    }

    private Task<RepositoryReadResult> LocateAsync(Sc02LeasedTarget target, GitHubReadSession session, CancellationToken token) =>
        target.Owner.Length > 0 && target.Repository.Length > 0
            ? Task.FromResult<RepositoryReadResult>(new RepositoryReadResult.Located(
                new(target.Owner, target.Repository, target.RepositoryId, target.OwnerId)))
            : reader.LocateRepositoryAsync(target.RepositoryId, target.OwnerId, session, token);

    public Task<Sc02JobPreparation> PrepareLeasedJobAsync(Sc02AssessmentLeaseStore leases, AssessmentJobLease lease,
        string installationToken, CancellationToken cancellationToken = default) =>
        PrepareLeasedJobAsync(leases, lease, new GitHubReadSession(installationToken), cancellationToken);

    private async Task<Sc02JobPreparation> PrepareLeasedJobAsync(Sc02AssessmentLeaseStore leases, AssessmentJobLease lease,
        GitHubReadSession session, CancellationToken cancellationToken = default)
    {
        var target = await leases.ReadLeasedTargetAsync(lease, cancellationToken);
        if (target is null)
            return new Sc02JobPreparation.LeaseUnavailable();

        var location = await LocateAsync(target, session, cancellationToken);
        if (location is RepositoryReadResult.Rejected unavailable)
            return new Sc02JobPreparation.TargetUnavailable(target.PolicyVersionId, unavailable);
        var repository = ((RepositoryReadResult.Located)location).Target;
        var reference = target.PinnedBranch;
        if (reference is null && CatalogCheckSettings.IsRepositoryCheck(target.CheckId))
            reference = await leases.TryPinRepositoryAsync(lease, repository.RepositoryId, cancellationToken);
        else if (reference is null)
        {
            var shared = target.InScopeRun ? await leases.ReadScopeRunBranchAsync(lease, repository.RepositoryId, cancellationToken) : null;
            if (shared is null)
            {
                var result = await reader.ReadBranchAsync(repository, session, cancellationToken: cancellationToken);
                if (result is RepositoryReadResult.Rejected rejection)
                    return new Sc02JobPreparation.TargetUnavailable(target.PolicyVersionId, rejection);
                if (result is not RepositoryReadResult.VerifiedBranch branch)
                    throw new InvalidOperationException("Expected a verified branch or a GitHub read failure.");
                shared = branch.Reference;
            }
            reference = await leases.TryPinBranchAsync(lease, repository.RepositoryId, shared, cancellationToken);
        }
        if (reference is null)
            return new Sc02JobPreparation.LeaseUnavailable();

        return new Sc02JobPreparation.Ready(new Sc02Job(lease.JobId, repository, reference,
            new Sc02PolicySnapshot(target.PolicyVersionId, target.RequiredApprovals, target.CheckId, target.ApprovedBypassActors, target.CatalogRequirement)));
    }

    public Task<Sc02LeasedRun?> RunLeasedAsync(Sc02AssessmentLeaseStore leases, AssessmentJobLease lease,
        string installationToken, CancellationToken cancellationToken = default) =>
        RunLeasedAsync(leases, lease, new GitHubReadSession(installationToken), cancellationToken);

    public async Task<Sc02LeasedRun?> RunLeasedAsync(Sc02AssessmentLeaseStore leases, AssessmentJobLease lease,
        GitHubReadSession session, CancellationToken cancellationToken = default)
    {
        var collectionStartedAt = DateTime.UtcNow;
        var preparation = await PrepareLeasedJobAsync(leases, lease, session, cancellationToken);
        BranchRestrictionRead[]? workflow = null;
        if (preparation is Sc02JobPreparation.Ready { Job.Policy.CheckId: "SC-11" or "SC-12" })
        {
            var saved = await leases.ReadScopeWorkflowReadingsAsync(lease, cancellationToken);
            workflow = saved.Select(row => new BranchRestrictionRead(row.Source, row.Reference, row.CollectedAt,
                row.Fields, row.Limitation, row.ReadStatus, row.HttpStatus)).ToArray();
        }
        var result = preparation switch
        {
            Sc02JobPreparation.Ready ready => await RunAsync(ready.Job, session, cancellationToken, workflow),
            Sc02JobPreparation.TargetUnavailable unavailable => new Sc02JobResult(lease.JobId,
                unavailable.PolicyVersionId, unavailable.Failure),
            Sc02JobPreparation.LeaseUnavailable => null,
            _ => throw new InvalidOperationException("Unknown assessment preparation outcome.")
        };

        if (result?.Outcome is RepositoryReadResult.CatalogRun catalog && workflow is { Length: > 0 })
            foreach (var read in catalog.Evidence)
                if (read.CollectedAt < collectionStartedAt)
                    collectionStartedAt = read.CollectedAt;
        return result is null ? null : new Sc02LeasedRun(result, collectionStartedAt, DateTime.UtcNow);
    }

    public Task<bool> PublishAsync(Sc02AssessmentResultStore store, AssessmentJobLease lease, Sc02LeasedRun run,
        CancellationToken cancellationToken = default) =>
        BuildPublication(lease, run) is { } publication ? store.PublishAsync(lease, publication, cancellationToken)
            : Task.FromResult(false);

    internal static Sc02Publication? BuildPublication(AssessmentJobLease lease, Sc02LeasedRun run)
    {
        if (run.Result.JobId != lease.JobId)
            return null;
        if (run.Result.Outcome is RepositoryReadResult.CatalogRun catalog)
        {
            var catalogReason = catalog.Limitation ?? (catalog.Verdict switch
            {
                ApprovalCheckVerdict.Satisfied => "CatalogRequirementMet",
                ApprovalCheckVerdict.Violated => "CatalogRequirementViolated",
                ApprovalCheckVerdict.NotApplicable => "CatalogRequirementNotApplicable",
                _ => "CatalogEvidenceIncomplete"
            });
            var proof = new Sc02Evidence("CatalogDecision", catalog.Scope.Reference,
                JsonSerializer.SerializeToElement(new { Verdict = catalog.Verdict.ToString(), catalog.Expected, catalog.Observed, catalog.Limitation }, JsonSerializerOptions.Web),
                null, run.CollectionFinishedAt, "Derived", null);
            return new Sc02Publication(run.Result.PolicyVersionId, catalog.Scope.RepositoryId, catalog.Scope.OwnerId,
                catalog.Scope.Reference, null, null, catalog.Verdict.ToString(), catalogReason, CatalogExplanation(catalog), catalog.Complete,
                run.CollectionStartedAt, run.CollectionFinishedAt, [.. ToAssessmentEvidence(catalog.Evidence), proof],
                CheckId: catalog.CheckId, CatalogExpected: catalog.Expected, CatalogObserved: catalog.Observed);
        }
        if (run.Result.Outcome is RepositoryReadResult.RulesetBypassRun bypass)
        {
            var (reasonCode, message) = bypass.Verdict switch
            {
                ApprovalCheckVerdict.Satisfied => ("BypassActorsApproved", "All observed bypass actors are approved for the applicable rulesets."),
                ApprovalCheckVerdict.Violated => ("UnapprovedBypass", "At least one applicable ruleset contains an unapproved actor or bypass mode."),
                ApprovalCheckVerdict.NotApplicable => ("NoApplicableRulesets", "The verified branch has no applicable active rulesets."),
                _ => ("InsufficientBypassCoverage", "Bypass approval could not be determined from the available evidence.")
            };
            var observed = bypass.Verdict is ApprovalCheckVerdict.Satisfied or ApprovalCheckVerdict.Violated
                ? (int?)bypass.ConfirmedViolations : null;
            return new Sc02Publication(run.Result.PolicyVersionId, bypass.Scope.RepositoryId,
                bypass.Scope.OwnerId, bypass.Scope.Reference, null, observed, bypass.Verdict.ToString(), reasonCode,
                message, bypass.Complete, run.CollectionStartedAt, run.CollectionFinishedAt,
                ToAssessmentEvidence(bypass.Evidence).ToArray(), CheckId: "SC-10");
        }
        if (run.Result.Outcome is RepositoryReadResult.BranchRestrictionRun requirement)
        {
            var result = requirement.Judgment;
            var forcePush = requirement.Restriction == BranchRestriction.ForcePush;
            var (code, message) = (requirement.Restriction, result.Verdict) switch
            {
                (BranchRestriction.ForcePush, ApprovalCheckVerdict.Satisfied) =>
                    ("ForcePushBlocked", "An applicable rule blocks force pushes. Bypass coverage is reported separately."),
                (BranchRestriction.ForcePush, ApprovalCheckVerdict.Violated) =>
                    ("ForcePushNotBlocked", "Both sources were checked and neither configures a force-push block."),
                (BranchRestriction.PullRequest, ApprovalCheckVerdict.Satisfied) =>
                    ("PullRequestRequired", "An applicable rule requires a pull request. Bypass coverage is reported separately."),
                (BranchRestriction.PullRequest, ApprovalCheckVerdict.Violated) =>
                    ("PullRequestNotRequired", "Both sources were checked and neither requires a pull request."),
                _ => ("InsufficientCoverage", "An unreadable or inconsistent source could still configure the restriction.")
            };
            return new Sc02Publication(run.Result.PolicyVersionId, result.Scope.RepositoryId,
                result.Scope.OwnerId, result.Scope.Reference, null, null, result.Verdict.ToString(), code, message,
                result.RulesetsComplete && result.ClassicProtectionComplete, run.CollectionStartedAt,
                run.CollectionFinishedAt, ToAssessmentEvidence(requirement.Evidence).ToArray(), result.Configured,
                forcePush ? "SC-03" : "SC-01");
        }

        if (run.Result.Outcome is not RepositoryReadResult.ApprovalCheckRun check)
            return null;

        var judgment = check.Judgment;
        var scope = judgment.Scope;
        var (reason, explanation) = judgment.Verdict switch
        {
            ApprovalCheckVerdict.Satisfied => ("MinimumMet", "The proven review requirement meets the policy minimum."),
            ApprovalCheckVerdict.Violated => ("BelowMinimum", "The configured review requirement is below the policy minimum."),
            _ => ("InsufficientCoverage", "Missing evidence could change the judgment.")
        };

        if (check.ClassicRead is not { } classic || check.RulesetReads.Count == 0)
            throw new InvalidOperationException("The judgment is missing its source observations.");

        var rulesLimitation = check.Rulesets.CoverageFailure?.Reason.ToString()
            ?? (judgment.RulesetsComplete ? null : "IncompleteRulesets");
        var effectiveRules = check.Rulesets.Rules.ToHashSet();
        var evidence = check.RulesetReads.Select(read => new Sc02Evidence("Rulesets", read.Reference,
            JsonSerializer.SerializeToElement(read.Rules.Select(rule => new
            {
                rule.Type, rule.RulesetId, rule.SourceType, rule.Source, rule.RequiredApprovingReviewCount,
                exclusionReason = !effectiveRules.Contains(rule) ? "ExcludedAfterRulesetReconciliation"
                    : rule.Type == "pull_request" && rule.RequiredApprovingReviewCount is null ? "ApprovalCountUnavailable" : null
            }), JsonSerializerOptions.Web), read.Failure?.Reason.ToString(),
            read.CollectedAt, read.ReadStatus, (int?)read.StatusCode, rulesLimitation)).ToList();
        evidence.Add(new Sc02Evidence("ClassicProtection", classic.Reference, JsonSerializer.SerializeToElement(new
        {
            requiredApprovingReviewCount = classic.ObservedApprovalCount
        }), classic.Failure?.Reason.ToString(), classic.CollectedAt, classic.ReadStatus, (int?)classic.StatusCode,
            check.ClassicEvidence.CoverageFailure?.Reason.ToString()));
        evidence.AddRange(check.BranchReads.Select(read => new Sc02Evidence("Branch", read.Reference,
            JsonSerializer.SerializeToElement(new { read.Protected, read.ClassicProtectionEnabled }, JsonSerializerOptions.Web), null,
            read.CollectedAt, read.ReadStatus, (int?)read.StatusCode)));
        return new Sc02Publication(run.Result.PolicyVersionId, scope.RepositoryId, scope.OwnerId,
            scope.Reference, judgment.RequiredApprovals, judgment.HighestProvenApprovals, judgment.Verdict.ToString(),
            reason, explanation, judgment.RulesetsComplete && judgment.ClassicProtectionComplete,
            run.CollectionStartedAt, run.CollectionFinishedAt, evidence);
    }

    private static string CatalogExplanation(RepositoryReadResult.CatalogRun catalog)
    {
        var explanation = catalog.Verdict switch
        {
            _ when catalog.Limitation == "ConflictingLatestAnalyses" =>
                "The latest matching analyses have the same timestamp and disagree on success.",
            ApprovalCheckVerdict.Satisfied => "The recorded evidence meets the pinned policy requirement.",
            ApprovalCheckVerdict.Violated when !catalog.Complete =>
                "The available evidence proves a violation. Some relevant evidence could not be verified.",
            ApprovalCheckVerdict.Violated => "The relevant sources were complete and the requirement was not met.",
            ApprovalCheckVerdict.NotApplicable => "The prerequisite for this check was verified absent.",
            _ => "An unavailable or conflicting source could change the judgment."
        };
        if (catalog.CheckId != "SC-24" || catalog.Observed is not { ValueKind: JsonValueKind.Object } observed
            || !observed.TryGetProperty("warningPresent", out var warning))
            return explanation;
        return warning.ValueKind switch
        {
            JsonValueKind.True => explanation + " The selected analysis reported a warning.",
            JsonValueKind.Null => explanation + " The warning status of the selected analysis is unknown.",
            _ => explanation
        };
    }

    internal static IEnumerable<Sc02Evidence> ToAssessmentEvidence(IEnumerable<BranchRestrictionRead> evidence, string sourcePrefix = "") =>
        evidence.Select(read => new Sc02Evidence(sourcePrefix + read.Source, read.Reference, read.Fields, read.Limitation,
            read.CollectedAt, read.ReadStatus, read.HttpStatus, read.CoverageLimitation));

    public Task<Sc02JobResult> RunAsync(Sc02Job job, string installationToken,
        CancellationToken cancellationToken = default) =>
        RunAsync(job, new GitHubReadSession(installationToken), cancellationToken);

    private async Task<Sc02JobResult> RunAsync(Sc02Job job, GitHubReadSession session, CancellationToken cancellationToken,
        IReadOnlyList<BranchRestrictionRead>? workflow = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(job.Policy);
        if (job.JobId == Guid.Empty || job.Policy.VersionId == Guid.Empty)
            throw new ArgumentException("The job and its pinned policy version must have valid IDs.", nameof(job));

        var outcome = job.Policy switch
        {
            { CheckId: "SC-01", RequiredApprovals: null } => await reader.RunBranchRestrictionAsync(job.Repository,
                session, job.ResolvedBranchReference, BranchRestriction.PullRequest, cancellationToken),
            { CheckId: "SC-03", RequiredApprovals: null } => await reader.RunBranchRestrictionAsync(job.Repository,
                session, job.ResolvedBranchReference, BranchRestriction.ForcePush, cancellationToken),
            { CheckId: "SC-10", RequiredApprovals: null } => await reader.RunRulesetBypassCheckAsync(job.Repository,
                session, job.ResolvedBranchReference, job.Policy.ApprovedBypassActors, cancellationToken),
            { CheckId: "SC-02", RequiredApprovals: int approvals } => await reader.RunApprovalCheckAsync(job.Repository,
                session, job.ResolvedBranchReference, approvals, cancellationToken),
            { CatalogRequirement: { } requirement } when CatalogCheckSettings.IsBranchCheck(job.Policy.CheckId)
                && CatalogCheckSettings.IsValid(job.Policy.CheckId, requirement) => await reader.RunCatalogBranchCheckAsync(
                    job.Repository, job.ResolvedBranchReference, job.Policy.CheckId, requirement, session, cancellationToken),
            { CatalogRequirement: { } requirement } when (CatalogCheckSettings.IsRepositoryCheck(job.Policy.CheckId)
                || job.Policy.CheckId == "SC-24") && CatalogCheckSettings.IsValid(job.Policy.CheckId, requirement) =>
                await reader.RunCatalogRepositoryCheckAsync(job.Repository, job.ResolvedBranchReference,
                    job.Policy.CheckId, requirement, session, cancellationToken, workflow),
            _ => throw new InvalidOperationException("The assessment snapshot does not contain a supported requirement.")
        };

        return new Sc02JobResult(job.JobId, job.Policy.VersionId, outcome);
    }
}
