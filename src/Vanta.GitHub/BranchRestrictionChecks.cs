using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vanta.GitHub;

public enum BranchRestriction
{
    PullRequest,
    ForcePush
}

public sealed record BranchRestrictionResult(GitHubBranchScope Scope, ApprovalCheckVerdict Verdict,
    bool? Configured, bool RulesetsComplete, bool ClassicProtectionComplete);

public sealed record BranchRestrictionRead(string Source, string Reference, DateTime CollectedAt,
    JsonElement Fields, string? Limitation, string ReadStatus, int? HttpStatus,
    string? CoverageLimitation = null);

public sealed partial class GitHubRepositoryReader
{
    public async Task<RepositoryReadResult> RunBranchRestrictionAsync(GitHubRepositoryTarget target,
        GitHubReadSession session, string pinnedReference, BranchRestriction restriction, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pinnedReference);
        var ruleType = restriction switch
        {
            BranchRestriction.PullRequest => "pull_request",
            BranchRestriction.ForcePush => "non_fast_forward",
            _ => throw new ArgumentOutOfRangeException(nameof(restriction))
        };
        var forcePush = restriction == BranchRestriction.ForcePush;
        var before = await ReadBranchObservationAsync(target, session, pinnedReference, cancellationToken);
        if (before.Verification is not RepositoryReadResult.VerifiedBranch branch)
            return before.Verification;

        var scope = new GitHubBranchScope(target.RepositoryId, target.OwnerId, branch.Reference);
        var (rules, rulesReads) = await ReadRulesForVerifiedBranchAsync(target, scope, session,
            cancellationToken, ReviewProjection.None);
        if (rules.CoverageFailure is { Reason: RepositoryReadFailure.RateLimited } rulesLimit)
            return rulesLimit;

        var (classic, classicFailure, classicRead) = await ReadClassicAsync(target, scope, session, cancellationToken);
        if (classicFailure is { Reason: RepositoryReadFailure.RateLimited })
            return classicFailure;

        var acceptedRules = rules.Rules.Where(rule => rule.Type == ruleType).ToHashSet();
        var detailReads = new List<(AppliedBranchRule Rule, BranchRestrictionRead Read)>();
        var rulesFailure = rules.CoverageFailure?.Reason.ToString();

        if (acceptedRules.Count != 0)
        {
            foreach (var rule in acceptedRules.OrderBy(rule => rule.RulesetId))
            {
                var (read, failure) = await ReadRulesetBypassAsync(target, rule, session, cancellationToken);
                if (failure is { Reason: RepositoryReadFailure.RateLimited })
                    return failure;
                detailReads.Add((rule, read));
            }

            // Reconfirm the effective rule identity before attaching actor metadata to the evidence.
            var (rechecked, recheckReads) = await ReadRulesForVerifiedBranchAsync(target, scope, session,
                cancellationToken, ReviewProjection.None);
            if (rechecked.CoverageFailure is { Reason: RepositoryReadFailure.RateLimited } confirmationLimit)
                return confirmationLimit;

            var recheckedRules = rechecked.Rules.Where(rule => rule.Type == ruleType).ToHashSet();
            if (!acceptedRules.SetEquals(recheckedRules))
            {
                rulesFailure = rechecked.CoverageFailure?.Reason.ToString() ?? "RulesetChangedDuringCollection";
                acceptedRules.IntersectWith(recheckedRules);
            }
            rulesFailure ??= rechecked.CoverageFailure?.Reason.ToString();
            rulesReads = rulesReads.Concat(recheckReads).ToArray();
        }

        var after = await ReadBranchObservationAsync(target, session, branch.Reference, cancellationToken);
        if (after.Verification is not RepositoryReadResult.VerifiedBranch)
            return after.Verification;

        var reviews = classic?.PullRequestReviews ?? default;
        var forcePushAllowed = ReadBoolean(Property(classic?.AllowForcePushes ?? default, "enabled"));
        var classicConfigured = forcePush ? !forcePushAllowed : ReadClassicPullRequestRequirement(reviews);
        var classicLimitation = classicFailure?.Reason.ToString();
        // A 404 alone is inconclusive. Two explicit observations of the verified branch can establish absence.
        if (rulesFailure is null && ConfirmsClassicAbsence(classicFailure, before, after, rules))
        {
            classicConfigured = false;
            classicLimitation = null;
        }
        else if (classicConfigured is null)
        {
            classicLimitation ??= forcePush ? "ForcePushSettingUnavailable" : "PullRequestReviewSettingUnavailable";
        }

        if (ProtectionChanged(before, after))
        {
            classicConfigured = null;
            classicLimitation = "BranchProtectionChangedDuringCollection";
        }

        var rulesComplete = rulesFailure is null;
        var classicComplete = classicConfigured is not null;
        bool? configured = acceptedRules.Count > 0 || classicConfigured == true ? true
            : rulesComplete && classicComplete ? false : null;
        var verdict = RequirementVerdict(configured);

        var evidenceKey = forcePush ? "nonFastForwardRules" : "pullRequestRules";
        var evidence = rulesReads.Select(read => SourceRead("Rulesets", read, new Dictionary<string, object>
        {
            [evidenceKey] = read.Rules.Where(acceptedRules.Contains)
                .Select(rule => new { rule.Type, rule.RulesetId, rule.SourceType, rule.Source }).ToArray()
        }, read.Failure?.Reason.ToString(), rulesFailure)).ToList();
        evidence.AddRange(detailReads.Select(detail => acceptedRules.Contains(detail.Rule)
            ? detail.Read
            : detail.Read with { Fields = JsonSerializer.SerializeToElement(new { detail.Rule.RulesetId }),
                CoverageLimitation = "RulesetNotConfirmedAfterRead" }));
        if (classicFailure?.StatusCode == HttpStatusCode.NotFound || classicLimitation == "BranchProtectionChangedDuringCollection")
        {
            evidence.Add(SourceRead("Branch", before.Read!, new { before.Protected, before.ClassicProtectionEnabled }, null));
            evidence.Add(SourceRead("Branch", after.Read!, new { after.Protected, after.ClassicProtectionEnabled }, null));
        }

        var administratorEnforcement = ReadBoolean(Property(classic?.EnforceAdmins ?? default, "enabled"));
        object classicFields;
        if (forcePush)
        {
            classicFields = new
            {
                forcePushBlocked = classicConfigured,
                allowForcePushesEnabled = forcePushAllowed,
                administratorEnforcement,
                bypassLimitation = classicConfigured == true && administratorEnforcement is null
                    ? "ClassicBypassCoverageIncomplete" : null
            };
        }
        else
        {
            var allowances = ReadClassicAllowances(Property(reviews, "bypass_pull_request_allowances"));
            classicFields = new
            {
                pullRequestRequired = classicConfigured,
                reviewSettingObserved = reviews.ValueKind.ToString(),
                requiredApprovingReviewCount = ReadApprovalCount(reviews),
                administratorEnforcement,
                bypassAllowances = allowances,
                bypassLimitation = classicConfigured == true && (administratorEnforcement is null || allowances is null)
                    ? "ClassicBypassCoverageIncomplete" : null
            };
        }
        var classicReadLimit = classicFailure?.Reason.ToString();
        if (classicReadLimit is null && classicLimitation is ("ForcePushSettingUnavailable" or "PullRequestReviewSettingUnavailable"))
            classicReadLimit = classicLimitation;
        evidence.Add(SourceRead("ClassicProtection", classicRead, classicFields, classicReadLimit, classicLimitation));

        return new RepositoryReadResult.BranchRestrictionRun(restriction,
            new(scope, verdict, configured, rulesComplete, classicComplete), evidence)
        {
            RetryableCoverageFailure = RetryableFailure(verdict, rules.CoverageFailure, classicFailure, rulesReads)
        };
    }

    private async Task<(BranchRestrictionRead Read, RepositoryReadResult.Rejected? Failure)> ReadRulesetBypassAsync(
        GitHubRepositoryTarget target, AppliedBranchRule rule, GitHubReadSession session, CancellationToken cancellationToken)
    {
        var (details, reading) = await ReadRulesetDetailAsync(target, rule.RulesetId, session, cancellationToken);
        var failure = reading.Failure;
        var matches = details?.Id == rule.RulesetId && details.SourceType == rule.SourceType
            && string.Equals(details.Source, rule.Source, StringComparison.OrdinalIgnoreCase)
            && details.Target == "branch" && details.Enforcement == "active"
            && details.Rules.ValueKind == JsonValueKind.Array
            && details.Rules.EnumerateArray().Any(item => ReadString(Property(item, "type")) == rule.Type);
        var actors = matches ? ReadBypassActors(details!.BypassActors) : null;
        var limitation = failure?.Reason.ToString() ?? (!matches ? "RulesetDetailDoesNotMatch"
            : actors is null ? "BypassActorsUnavailable" : null);
        var read = SourceRead("RulesetBypass", reading,
            new { rule.RulesetId, rule.SourceType, rule.Source, bypassActors = actors }, limitation);
        return (read, failure);
    }

    private async Task<(RulesetDetail? Detail, GitHubEvidenceRead Read)> ReadRulesetDetailAsync(
        GitHubRepositoryTarget target, long rulesetId, GitHubReadSession session, CancellationToken token)
    {
        var id = rulesetId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var uri = new Uri(RepositoryUri(target).AbsoluteUri + $"/rulesets/{id}?includes_parents=true");
        var (detail, error, _, collected, status) = await ReadJsonAsync<RulesetDetail>(uri, session, token);
        return (detail, new GitHubEvidenceRead(uri.PathAndQuery, collected, [], status, error));
    }

    private static bool? ReadClassicPullRequestRequirement(JsonElement reviews)
    {
        if (reviews.ValueKind == JsonValueKind.Null)
            return false;
        if (ReadApprovalCount(reviews) is not null
            || ReadBoolean(Property(reviews, "dismiss_stale_reviews")) is not null
            || ReadBoolean(Property(reviews, "require_code_owner_reviews")) is not null
            || ReadBoolean(Property(reviews, "require_last_push_approval")) is not null)
            return true;
        return null;
    }

    private static Dictionary<string, int>? ReadClassicAllowances(JsonElement allowances)
    {
        var counts = new Dictionary<string, int>();
        foreach (var type in new[] { "users", "teams", "apps" })
        {
            var items = Property(allowances, type);
            if (items.ValueKind != JsonValueKind.Array || items.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object))
                return null;
            counts.Add(type, items.GetArrayLength());
        }
        return counts;
    }

    private static IReadOnlyList<RulesetBypassActor>? ReadBypassActors(JsonElement actors)
    {
        if (actors.ValueKind != JsonValueKind.Array)
            return null;

        var result = new List<RulesetBypassActor>();
        foreach (var actor in actors.EnumerateArray())
        {
            var type = ReadString(Property(actor, "actor_type"));
            var mode = ReadString(Property(actor, "bypass_mode"));
            var idValue = Property(actor, "actor_id");
            long? id = idValue.ValueKind == JsonValueKind.Number && idValue.TryGetInt64(out var parsed) ? parsed : null;
            if (type is not ("Integration" or "OrganizationAdmin" or "RepositoryRole" or "Team" or "DeployKey" or "EnterpriseOwner" or "EnterpriseRole" or "User")
                || mode is not ("always" or "pull_request" or "exempt")
                || ((type is not ("OrganizationAdmin" or "DeployKey" or "EnterpriseOwner")) && id is not > 0))
                return null;
            result.Add(new(type, id, mode));
        }
        return result;
    }

    private static BranchRestrictionRead SourceRead(string source, GitHubEvidenceRead read, object fields, string? limitation,
        string? coverageLimitation = null) =>
        new(source, read.Reference, read.CollectedAt, JsonSerializer.SerializeToElement(fields, JsonSerializerOptions.Web),
            limitation, read.ReadStatus == "Succeeded" && limitation is not null ? "Incomplete" : read.ReadStatus,
            (int?)read.StatusCode, coverageLimitation);

    private static JsonElement Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var property) ? property : default;

    private static bool? ReadBoolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static string? ReadString(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed record RulesetDetail(long? Id, string? Source, string? Target, string? Enforcement, JsonElement Rules,
        [property: JsonPropertyName("source_type")] string? SourceType,
        [property: JsonPropertyName("bypass_actors")] JsonElement BypassActors, JsonElement Conditions);

    private sealed record RulesetBypassActor(string ActorType, long? ActorId, string BypassMode);
}
