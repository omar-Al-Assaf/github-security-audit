using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vanta.GitHub;

public sealed partial class GitHubRepositoryReader
{
    public async Task<RepositoryReadResult> RunRulesetBypassCheckAsync(GitHubRepositoryTarget target,
        GitHubReadSession session, string pinnedReference, JsonElement? approvedActors, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pinnedReference);
        var before = await ReadBranchObservationAsync(target, session, pinnedReference, token);
        if (before.Verification is not RepositoryReadResult.VerifiedBranch branch)
            return before.Verification;

        var scope = new GitHubBranchScope(target.RepositoryId, target.OwnerId, branch.Reference);
        var approvals = ReadBypassApprovals(approvedActors);
        var evidence = new List<BranchRestrictionRead> { SourceRead("Branch", before.Read!, new { scope.Reference }, null) };
        var (status, violations, failure) = await CollectBypassEvidenceAsync(target, scope, session, approvals, evidence, token);
        if (failure is { Reason: RepositoryReadFailure.RateLimited })
            return failure;
        if (status == BypassCoverage.Changed && violations == 0)
        {
            for (var index = 1; index < evidence.Count; index++)
            {
                var previous = evidence[index];
                var fields = JsonNode.Parse(previous.Fields.GetRawText());
                var marked = fields as JsonObject ?? new JsonObject { ["rules"] = fields };
                marked["superseded"] = true;
                evidence[index] = previous with { Fields = JsonSerializer.SerializeToElement(marked) };
            }
            (status, violations, failure) = await CollectBypassEvidenceAsync(target, scope, session, approvals, evidence, token);
            if (failure is { Reason: RepositoryReadFailure.RateLimited })
                return failure;
        }

        var after = await ReadBranchObservationAsync(target, session, scope.Reference, token);
        if (after.Verification is not RepositoryReadResult.VerifiedBranch)
            return after.Verification;
        evidence.Add(SourceRead("Branch", after.Read!, new { scope.Reference }, null));

        var verdict = violations > 0 ? ApprovalCheckVerdict.Violated : status switch
        {
            BypassCoverage.Empty => ApprovalCheckVerdict.NotApplicable,
            BypassCoverage.Complete => ApprovalCheckVerdict.Satisfied,
            _ => ApprovalCheckVerdict.Inconclusive
        };
        return new RepositoryReadResult.RulesetBypassRun(scope, verdict,
            status is BypassCoverage.Empty or BypassCoverage.Complete, violations, evidence,
            verdict == ApprovalCheckVerdict.Inconclusive ? failure : null);
    }

    private async Task<(BypassCoverage Coverage, int Violations, RepositoryReadResult.Rejected? Retry)> CollectBypassEvidenceAsync(
        GitHubRepositoryTarget target, GitHubBranchScope scope, GitHubReadSession session,
        IReadOnlyList<BypassApproval>? approvals, List<BranchRestrictionRead> evidence, CancellationToken token)
    {
        var (inventory, pages) = await ReadRulesForVerifiedBranchAsync(target, scope, session, token, ReviewProjection.None);
        var groups = BypassGroups(inventory, pages, evidence, out var complete);
        if (inventory.CoverageFailure is { Reason: RepositoryReadFailure.RateLimited } limit)
            return (BypassCoverage.Incomplete, 0, limit);
        if (groups.Count == 0)
            return (complete ? BypassCoverage.Empty : BypassCoverage.Incomplete, 0,
                RetryableFailure(ApprovalCheckVerdict.Inconclusive, inventory.CoverageFailure, null, pages));

        var details = new Dictionary<BypassRuleset, (RulesetDetail? Data, GitHubEvidenceRead Read)>();
        foreach (var group in groups.Keys)
        {
            var detail = await ReadRulesetDetailAsync(target, group.Id, session, token);
            if (detail.Read.Failure is { Reason: RepositoryReadFailure.RateLimited } detailLimit)
                return (BypassCoverage.Incomplete, 0, detailLimit);
            details.Add(group, detail);
        }

        var (confirmation, confirmedPages) = await ReadRulesForVerifiedBranchAsync(target, scope, session, token, ReviewProjection.None);
        var confirmed = BypassGroups(confirmation, confirmedPages, evidence, out var confirmationComplete);
        if (confirmation.CoverageFailure is { Reason: RepositoryReadFailure.RateLimited } confirmationLimit)
            return (BypassCoverage.Incomplete, 0, confirmationLimit);

        var changed = complete && confirmationComplete && groups.Count != confirmed.Count;
        complete &= confirmationComplete && groups.Count == confirmed.Count;
        var violations = 0;
        foreach (var (group, types) in groups)
        {
            var (detail, read) = details[group];
            var bound = confirmed.TryGetValue(group, out var confirmedTypes) && types.SequenceEqual(confirmedTypes);
            var identityMatches = bound && MatchesBypassRuleset(detail, group, types);
            string? limitation = read.Failure?.Reason.ToString();
            var list = detail?.BypassActors ?? default;
            IReadOnlyList<BypassAssessment>? actors = null;
            if (!bound || (limitation is null && !identityMatches))
            {
                changed = true;
                limitation ??= "RulesetChangedDuringCollection";
            }
            else if (limitation is null)
            {
                if (list.ValueKind == JsonValueKind.Array)
                {
                    actors = list.EnumerateArray().Select(actor => AssessBypassActor(group, actor, approvals)).ToArray();
                    violations += actors.Where(actor => actor.Outcome == "Violated")
                        .Select(actor => (actor.ActorType, Id: IsBypassClass(actor.ActorType) ? null : actor.ActorId)).Distinct().Count();
                    limitation = actors.FirstOrDefault(actor => actor.Outcome == "Inconclusive")?.Reason;
                }
                else
                    limitation = list.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                        ? "BypassActorsUnavailable" : "InvalidBypassActors";
            }

            complete &= limitation is null;
            evidence.Add(SourceRead("RulesetBypass", read, new
            {
                rulesetId = group.Id, group.SourceType, group.Source, applicableRuleTypes = types,
                detailIdentity = detail is null ? null : new { detail.Id, detail.SourceType, detail.Source, detail.Target, detail.Enforcement },
                bypassActors = actors,
                listState = detail is not null && !identityMatches ? "Unverified"
                    : list.ValueKind == JsonValueKind.Array ? "Visible"
                    : list.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "Unavailable" : "Invalid"
            }, read.Failure?.Reason.ToString() ?? limitation, limitation));
        }

        var retry = RetryableFailure(ApprovalCheckVerdict.Inconclusive, inventory.CoverageFailure,
            confirmation.CoverageFailure, pages.Concat(confirmedPages).Concat(details.Values.Select(detail => detail.Read)).ToArray());
        return (changed ? BypassCoverage.Changed : complete ? BypassCoverage.Complete : BypassCoverage.Incomplete, violations, retry);
    }

    private static Dictionary<BypassRuleset, string[]> BypassGroups(RepositoryReadResult.BranchRules inventory,
        IReadOnlyList<GitHubEvidenceRead> reads, List<BranchRestrictionRead> evidence, out bool complete)
    {
        var groups = new Dictionary<BypassRuleset, string[]>();
        var limitation = inventory.CoverageFailure?.Reason.ToString();
        var rawRules = reads.SelectMany(read => read.Rules).ToLookup(rule => rule.RulesetId);
        foreach (var rules in inventory.Rules.GroupBy(rule => rule.RulesetId))
        {
            var identities = rules.Select(rule => BypassRuleset.Create(rule.RulesetId, rule.SourceType, rule.Source)).Distinct().ToArray();
            if (identities.Length != 1 || identities[0] is not { } identity
                || rawRules[identity.Id].Any(rule => BypassRuleset.Create(rule.RulesetId, rule.SourceType, rule.Source) != identity))
            {
                limitation ??= "ConflictingRulesetIdentity";
                continue;
            }
            groups.Add(identity, rules.Select(rule => rule.Type).Distinct().Order(StringComparer.Ordinal).ToArray());
        }
        complete = limitation is null;
        evidence.AddRange(reads.Select(read => SourceRead("Rulesets", read, read.Rules,
            read.Failure?.Reason.ToString(), limitation)));
        return groups;
    }

    private static bool MatchesBypassRuleset(RulesetDetail? detail, BypassRuleset group, string[] types)
    {
        if (detail is not { Id: > 0, Target: "branch", Enforcement: "active" }
            || BypassRuleset.Create(detail.Id.Value, detail.SourceType, detail.Source) != group
            || detail.Rules.ValueKind != JsonValueKind.Array)
            return false;
        return types.SequenceEqual(detail.Rules.EnumerateArray().Select(rule => ReadString(Property(rule, "type")))
            .Distinct().Order(StringComparer.Ordinal));
    }

    private static BypassAssessment AssessBypassActor(BypassRuleset group, JsonElement actor, IReadOnlyList<BypassApproval>? approvals)
    {
        var type = ReadString(Property(actor, "actor_type"));
        var id = Property(actor, "actor_id");
        var rawId = ReadBypassId(id);
        var mode = ReadString(Property(actor, "bypass_mode"));
        var identity = BypassIdentity.Create(type, id);
        if (identity is null)
            return new(type, rawId, mode, "Inconclusive", "ActorIdentityUnavailable");
        if (approvals is null)
            return new(type, rawId, mode, "Inconclusive", "ApprovalPolicyUnavailable");

        var matches = approvals.Where(approval => approval.Group == group && approval.Actor == identity).ToArray();
        if (matches.Length == 0)
            return new(type, rawId, mode, "Violated", "UnapprovedActor");
        if (matches.Any(approval => approval.Mode is null || approval.Mode == mode))
            return new(type, rawId, mode, "Satisfied", null);
        return IsBypassMode(mode) ? new(type, rawId, mode, "Violated", "UnapprovedBypassMode")
            : new(type, rawId, mode, "Inconclusive", "BypassModeUnavailable");
    }

    private static IReadOnlyList<BypassApproval>? ReadBypassApprovals(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Array } entries)
            return null;
        var result = new List<BypassApproval>();
        foreach (var entry in entries.EnumerateArray())
        {
            var group = BypassRuleset.Create(ReadBypassId(Property(entry, "rulesetId")),
                ReadString(Property(entry, "sourceType")), ReadString(Property(entry, "source")));
            var actor = BypassIdentity.Create(ReadString(Property(entry, "actorType")), Property(entry, "actorId"));
            var modeValue = Property(entry, "bypassMode");
            var mode = ReadString(modeValue);
            if (group is null || actor is null
                || (modeValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && !IsBypassMode(mode)))
                return null;
            result.Add(new(group, actor, mode));
        }
        return result;
    }

    private static long? ReadBypassId(JsonElement item) =>
        item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var id) ? id : null;
    private static bool IsBypassClass(string? type) => type is "OrganizationAdmin" or "DeployKey" or "EnterpriseOwner";
    private static bool IsBypassMode(string? value) => value is "always" or "pull_request" or "exempt";

    private enum BypassCoverage { Incomplete, Changed, Empty, Complete }
    private sealed record BypassRuleset(long Id, string SourceType, string Source)
    {
        public static BypassRuleset? Create(long? id, string? type, string? source) =>
            id is > 0 && type is "Repository" or "Organization" or "Enterprise" && !string.IsNullOrWhiteSpace(source)
                ? new(id.Value, type, source.ToLowerInvariant()) : null;
    }
    private sealed record BypassIdentity(string Type, long? Id)
    {
        public static BypassIdentity? Create(string? type, JsonElement rawId) => type switch
        {
            "OrganizationAdmin" or "EnterpriseOwner" => new(type, null),
            "DeployKey" when rawId.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined => new(type, null),
            "Integration" or "RepositoryRole" or "Team" or "User" or "EnterpriseRole"
                when ReadBypassId(rawId) is > 0 and var id => new(type, id),
            _ => null
        };
    }
    private sealed record BypassApproval(BypassRuleset Group, BypassIdentity Actor, string? Mode);
    private sealed record BypassAssessment(string? ActorType, long? ActorId, string? BypassMode, string Outcome, string? Reason);
}
