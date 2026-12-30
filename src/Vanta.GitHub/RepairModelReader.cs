using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vanta.GitHub;

public sealed record RepairRuleLayer(long RulesetId, bool OwnedByRepository, bool ExactBranch,
    bool RequiresPullRequest, bool RequiresApproval, bool BlocksForcePush, IReadOnlyList<long>? BypassedUserIds = null,
    IReadOnlyDictionary<long, long[]>? BypassTeamMembers = null, int? RecordedReviewCount = null,
    IReadOnlyDictionary<long, long[]>? PullRequestBypassTeams = null, bool RestrictsCreation = false, bool BlocksDeletion = false)
{
    public int ReviewCount => RecordedReviewCount ?? (RequiresApproval ? 1 : 0);
}

public sealed record RepairModelRead(string? Limitation, bool Unsupported,
    IReadOnlyList<RepairRuleLayer> Layers, IReadOnlyDictionary<long, bool> CanWrite,
    IReadOnlyList<BranchRestrictionRead> Reads, RepositoryReadResult.Rejected? Retry = null, bool? IsDefaultBranch = null);

public sealed partial class GitHubRepositoryReader
{
    public async Task<RepairModelRead> ReadRepairModelAsync(GitHubRepositoryTarget target, string branch,
        IEnumerable<(long UserId, string Login)> users, bool hasPullRequestGoals, GitHubReadSession session, CancellationToken token,
        bool verifyDeletion = false)
    {
        var reads = new List<BranchRestrictionRead>();
        var roles = new Dictionary<long, bool>();
        var layers = new List<RepairRuleLayer>();
        var actors = users.DistinctBy(user => user.UserId).ToArray();
        var teamMembers = new Dictionary<long, HashSet<long>>();
        var before = await ReadBranchObservationAsync(target, session, branch, token);
        if (verifyDeletion && before.RepositoryRead is { } beforeMetadata)
            Add("RepositoryDefaultBranch", beforeMetadata, new { before.DefaultBranch });
        if (before.Read is null)
            return Blocked("BranchUnavailable", before.Verification as RepositoryReadResult.Rejected);
        Add("Branch", before.Read, new { before.Protected, before.ClassicProtectionEnabled });
        var scope = new GitHubBranchScope(target.RepositoryId, target.OwnerId, branch);
        var repoUri = RepositoryUri(target);
        var (repository, repositoryError, _, repoAt, repoStatus) = await ReadJsonAsync<RepairRepository>(
            repoUri, session, token);
        Add("Repository", new(repoUri.AbsolutePath, repoAt, [], repoStatus, repositoryError), new
        {
            repository?.Id, OwnerId = repository?.Owner?.Id, repository?.Archived, repository?.Disabled, repository?.DefaultBranch,
            repository?.AllowMergeCommit, repository?.AllowSquashMerge, repository?.AllowRebaseMerge
        });
        if (repository?.Id != target.RepositoryId || repository.Owner?.Id != target.OwnerId
            || repository.Archived is null || repository.Disabled is null)
            return Blocked("RepositoryEligibilityUnverified", repositoryError);
        if (repository.Archived == true || repository.Disabled == true)
            return Blocked("RepositoryOutsideRepairModel", unsupported: true);
        if (hasPullRequestGoals && repository.AllowMergeCommit != true && repository.AllowSquashMerge != true
            && repository.AllowRebaseMerge != true)
            return repository.AllowMergeCommit is null || repository.AllowSquashMerge is null || repository.AllowRebaseMerge is null
                ? Blocked("RepositoryMergeMethodsUnverified") : Blocked("RepositoryMergeDisabled", unsupported: true);

        var (inventory, pages) = await ReadRulesForVerifiedBranchAsync(target, scope, session, token, ReviewProjection.Repair);
        foreach (var page in pages)
            Add("Rulesets", page, page.Rules);
        if (inventory.CoverageFailure is not null)
            return Blocked("RulesetInventoryIncomplete", inventory.CoverageFailure);

        var (classic, classicFailure, classicRead) = await ReadClassicAsync(target, scope, session, token);
        Add("ClassicProtection", classicRead, new { Present = classic is not null });
        if (classic is not null)
            return Blocked("ClassicProtectionOutsideRepairModel", unsupported: true);
        if (classicFailure?.StatusCode != HttpStatusCode.NotFound
            || before.ClassicProtectionEnabled != false && (before.ClassicProtectionEnabled is not null || before.Protected != false))
            return Blocked("ClassicProtectionNotVerifiedAbsent", classicFailure);

        var details = new Dictionary<long, RulesetDetail>();
        foreach (var ruleset in inventory.Rules.GroupBy(rule => rule.RulesetId))
        {
            var (detail, read) = await ReadRulesetDetailAsync(target, ruleset.Key, session, token);
            Add("RulesetDetails", read, RepairDetailFields(detail));
            if (!Matches(detail, ruleset))
                return Blocked("RulesetDetailsUnverified", read.Failure);
            if (detail!.BypassActors.ValueKind != JsonValueKind.Array)
                return Blocked("BypassActorsUnavailable");
            var bypass = ReadBypassActors(detail.BypassActors);
            if (bypass is null || bypass.Any(actor => actor is not { ActorType: "Team", BypassMode: "always" or "pull_request", ActorId: > 0 }))
                return Blocked("BypassActorEligibilityOutsideRepairModel", unsupported: true);
            var layerTeams = new Dictionary<long, long[]>();
            var prOnlyTeams = new Dictionary<long, long[]>();
            foreach (var id in bypass.Select(actor => actor.ActorId!.Value).Distinct().Order())
            {
                if (!teamMembers.TryGetValue(id, out var members))
                {
                    var membership = await ReadRepairTeamAsync(target.OwnerId, id, actors, session, reads, token);
                    if (membership.Members is not { } observed)
                        return Blocked("BypassTeamMembershipUnverified", membership.Error);
                    members = observed;
                    teamMembers.Add(id, members);
                }
                var verified = members.Order().ToArray();
                if (bypass.Any(actor => actor.ActorId == id && actor.BypassMode == "always"))
                    layerTeams.Add(id, verified);
                if (bypass.Any(actor => actor.ActorId == id && actor.BypassMode == "pull_request"))
                    prOnlyTeams.Add(id, verified);
            }
            if (detail.Rules.ValueKind != JsonValueKind.Array)
                return Blocked("RulesetRulesUnavailable");

            var types = detail.Rules.EnumerateArray().Select(rule => ReadString(Property(rule, "type"))).ToArray();
            if (types.Any(type => type is not ("pull_request" or "non_fast_forward" or "creation" or "deletion")))
                return Blocked("RuleOutsideRepairModel", unsupported: true);
            if (!types.Order(StringComparer.Ordinal).SequenceEqual(ruleset.Select(rule => rule.Type).Order(StringComparer.Ordinal)))
                return Blocked("ChangedRulesetInventory");
            if (types.Count(type => type == "pull_request") > 1)
                return Blocked("RulesetDetailsUnverified");
            var pr = detail.Rules.EnumerateArray().SingleOrDefault(rule => ReadString(Property(rule, "type")) == "pull_request");
            int? count = null;
            if (pr.ValueKind != JsonValueKind.Undefined)
            {
                var parameters = Property(pr, "parameters");
                count = ReadApprovalCount(parameters);
                var listed = ruleset.Single(rule => rule.Type == "pull_request");
                var limitation = ReviewLimitation(parameters, count);
                if (listed.RequiredApprovingReviewCount != count || listed.RepairLimitation != limitation)
                    return Blocked("PullRequestRequirementUnavailable");
                if (limitation is not null)
                    return Blocked(limitation, unsupported: limitation != "PullRequestRequirementUnavailable");
            }
            var local = detail.SourceType == "Repository"
                && string.Equals(detail.Source, $"{target.Owner}/{target.Repository}", StringComparison.OrdinalIgnoreCase);
            layers.Add(new(ruleset.Key, local, ExactBranch(detail.Conditions, branch),
                count is not null, count > 0, types.Contains("non_fast_forward"), BypassTeamMembers: layerTeams, RecordedReviewCount: count,
                PullRequestBypassTeams: prOnlyTeams, RestrictsCreation: types.Contains("creation"), BlocksDeletion: types.Contains("deletion")));
            details.Add(ruleset.Key, detail);
        }

        foreach (var (id, login) in actors)
        {
            var uri = new Uri(RepositoryUri(target).AbsoluteUri + $"/collaborators/{Uri.EscapeDataString(login)}/permission");
            var (permission, failure, _, at, status) = await ReadJsonAsync<RepairPermission>(uri, session, token);
            var exact = permission?.User?.Id == id && string.Equals(permission.User.Login, login, StringComparison.OrdinalIgnoreCase);
            var read = new GitHubEvidenceRead(uri.AbsolutePath, at, [], status, failure);
            Add("ActorPermission", read, new { UserId = id, Verified = exact, permission?.RoleName, permission?.Permission });
            if (!exact || permission?.RoleName is null)
                return Blocked("ActorEligibilityUnverified", failure);
            if (permission.RoleName is not ("read" or "triage" or "write" or "maintain" or "admin" or "none"))
                return Blocked("ActorRoleOutsideRepairModel", unsupported: true);
            roles.Add(id, permission.RoleName is "write" or "maintain" or "admin");
        }

        foreach (var (id, initial) in details)
        {
            var (confirmed, read) = await ReadRulesetDetailAsync(target, id, session, token);
            Add("RulesetDetails", read, RepairDetailFields(confirmed));
            if (confirmed is null || confirmed.Id != initial.Id || confirmed.Source != initial.Source
                || confirmed.SourceType != initial.SourceType || confirmed.Target != initial.Target
                || confirmed.Enforcement != initial.Enforcement || !JsonElement.DeepEquals(confirmed.Rules, initial.Rules)
                || !JsonElement.DeepEquals(confirmed.BypassActors, initial.BypassActors)
                || !SameConditions(confirmed.Conditions, initial.Conditions))
                return Blocked("ChangedRulesetDetails", read.Failure);
        }
        foreach (var (id, initial) in teamMembers)
        {
            var membership = await ReadRepairTeamAsync(target.OwnerId, id, actors, session, reads, token);
            if (membership.Members is not { } confirmed || !initial.SetEquals(confirmed))
                return Blocked("ChangedBypassTeamMembership", membership.Error);
        }
        var (confirmation, confirmationPages) = await ReadRulesForVerifiedBranchAsync(target, scope, session, token, ReviewProjection.Repair);
        foreach (var page in confirmationPages)
            Add("Rulesets", page, page.Rules);
        if (confirmation.CoverageFailure is not null || !inventory.Rules.ToHashSet().SetEquals(confirmation.Rules))
            return Blocked("ChangedRulesetInventory", confirmation.CoverageFailure);
        var after = await ReadBranchObservationAsync(target, session, branch, token);
        if (verifyDeletion && after.RepositoryRead is { } afterMetadata)
            Add("RepositoryDefaultBranch", afterMetadata, new { after.DefaultBranch });
        if (after.Read is null)
            return Blocked("BranchUnavailable", after.Verification as RepositoryReadResult.Rejected);
        Add("Branch", after.Read, new { after.Protected, after.ClassicProtectionEnabled });
        if (before.Protected != after.Protected || before.ClassicProtectionEnabled != after.ClassicProtectionEnabled)
            return Blocked("ChangedBranchProtection");
        bool? isDefault = null;
        if (!string.IsNullOrEmpty(repository.DefaultBranch) && before.DefaultBranch is not null && after.DefaultBranch is not null)
        {
            bool matches = branch == BranchReferencePrefix + repository.DefaultBranch;
            if (matches == (branch == BranchReferencePrefix + before.DefaultBranch) && matches == (branch == BranchReferencePrefix + after.DefaultBranch))
                isDefault = matches;
        }
        if (verifyDeletion && isDefault is null)
            return Blocked("DefaultBranchStatusUnverified");
        return new(null, false, layers, roles, reads, IsDefaultBranch: isDefault);

        void Add(string source, GitHubEvidenceRead read, object fields) =>
            reads.Add(SourceRead(source, read, fields, read.Failure?.Reason.ToString()));
        RepairModelRead Blocked(string reason, RepositoryReadResult.Rejected? failure = null, bool unsupported = false) =>
            new(reason, unsupported, [], roles, reads,
                failure?.Reason == RepositoryReadFailure.RateLimited || IsTransportOrServerError(failure) ? failure : null);
    }

    private async Task<(HashSet<long>? Members, RepositoryReadResult.Rejected? Error)> ReadRepairTeamAsync(long owner, long team,
        (long UserId, string Login)[] users, GitHubReadSession session, List<BranchRestrictionRead> evidence, CancellationToken token)
    {
        var uri = new Uri(GitHubApi, FormattableString.Invariant($"organizations/{owner}/team/{team}"));
        var (identity, failure, _, time, status) = await ReadJsonAsync<RepairTeam>(uri, session, token);
        var verified = identity?.Id == team && identity.Organization?.Id == owner;
        evidence.Add(SourceRead("BypassTeam", new(uri.AbsolutePath, time, [], status, failure),
            new { TeamId = team, Verified = verified }, failure?.Reason.ToString()));
        if (!verified)
            return (null, failure);
        var members = new HashSet<long>();
        foreach (var (id, login) in users)
        {
            var address = new Uri(uri.AbsoluteUri + "/memberships/" + Uri.EscapeDataString(login));
            var (member, error, _, at, http) = await ReadJsonAsync<RepairTeamMember>(address, session, token);
            evidence.Add(SourceRead("TeamMembership", new(address.AbsolutePath, at, [], http, error),
                new { TeamId = team, UserId = id, member?.State }, error?.Reason.ToString()));
            // The team identity read establishes visibility. Other failures cannot prove non-membership.
            if (error?.StatusCode == HttpStatusCode.NotFound || member?.State == "pending")
                continue;
            if (member?.State != "active")
                return (null, error);
            members.Add(id);
        }
        return (members, null);
    }

    private static bool Matches(RulesetDetail? detail, IGrouping<long, AppliedBranchRule> ruleset) =>
        detail?.Id == ruleset.Key && detail.Target == "branch" && detail.Enforcement == "active"
        && ruleset.All(rule => detail.SourceType == rule.SourceType
            && string.Equals(detail.Source, rule.Source, StringComparison.OrdinalIgnoreCase));

    // A count alone cannot establish that an unapproved PR may merge. Apply the same
    // supported-model boundary to both active-rule inventories and the ruleset detail.
    private static string? ReviewLimitation(JsonElement parameters, int? count)
    {
        if (count is null || ReadBoolean(Property(parameters, "require_last_push_approval")) is null
            || ReadBoolean(Property(parameters, "require_code_owner_review")) is null
            || ReadBoolean(Property(parameters, "required_review_thread_resolution")) is null
            || ReadBoolean(Property(parameters, "dismiss_stale_reviews_on_push")) is null)
            return "PullRequestRequirementUnavailable";
        if (count > 10 || parameters.EnumerateObject().Any(OutsideSimpleReviewModel))
            return "PullRequestRequirementOutsideRepairModel";
        var methods = Property(parameters, "allowed_merge_methods");
        if (methods.ValueKind != JsonValueKind.Undefined &&
            (methods.ValueKind != JsonValueKind.Array || methods.GetArrayLength() != 3
            || !methods.EnumerateArray().Select(ReadString).ToHashSet().SetEquals(["merge", "squash", "rebase"])))
            return "RestrictedMergeMethodsOutsideRepairModel";
        return null;
    }

    private static bool OutsideSimpleReviewModel(JsonProperty parameter) => parameter.Name switch
    {
        "required_approving_review_count" or "allowed_merge_methods" => false, // Checked separately.
        "required_reviewers" => parameter.Value.ValueKind != JsonValueKind.Array || parameter.Value.GetArrayLength() != 0,
        _ => parameter.Value.ValueKind != JsonValueKind.False
    };

    private static bool ExactBranch(JsonElement conditions, string branch)
    {
        var reference = Property(conditions, "ref_name");
        var include = Property(reference, "include");
        var exclude = Property(reference, "exclude");
        return include.ValueKind == JsonValueKind.Array && include.GetArrayLength() == 1
            && ReadString(include[0]) == branch && exclude.ValueKind == JsonValueKind.Array
            && exclude.GetArrayLength() == 0 && conditions.EnumerateObject().Count() == 1;
    }

    private static bool SameConditions(JsonElement left, JsonElement right) =>
        left.ValueKind == JsonValueKind.Undefined || right.ValueKind == JsonValueKind.Undefined
            ? left.ValueKind == right.ValueKind : JsonElement.DeepEquals(left, right);

    private static object RepairDetailFields(RulesetDetail? detail) => new
    {
        detail?.Id, detail?.Source, detail?.SourceType, detail?.Target, detail?.Enforcement,
        Conditions = detail?.Conditions is { ValueKind: not JsonValueKind.Undefined } conditions ? (JsonElement?)conditions : null,
        Rules = detail?.Rules is { ValueKind: not JsonValueKind.Undefined } rules ? (JsonElement?)rules : null,
        BypassCount = detail?.BypassActors is { ValueKind: JsonValueKind.Array } list ? (int?)list.GetArrayLength() : null,
        BypassActors = detail?.BypassActors is { ValueKind: JsonValueKind.Array } actors ? ReadBypassActors(actors) : null
    };

    private sealed record RepairPermission(string? Permission, [property: JsonPropertyName("role_name")] string? RoleName,
        RepairUser? User);
    private sealed record RepairUser(long Id, string? Login);
    private sealed record RepairTeam(long Id, OwnerPayload? Organization);
    private sealed record RepairTeamMember(string? State);
    private sealed record RepairRepository(long Id, OwnerPayload? Owner, bool? Archived, bool? Disabled,
        [property: JsonPropertyName("default_branch")] string? DefaultBranch,
        [property: JsonPropertyName("allow_merge_commit")] bool? AllowMergeCommit,
        [property: JsonPropertyName("allow_squash_merge")] bool? AllowSquashMerge,
        [property: JsonPropertyName("allow_rebase_merge")] bool? AllowRebaseMerge);
}
