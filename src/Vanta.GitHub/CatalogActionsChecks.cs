using System.Text.Json;

namespace Vanta.GitHub;

public sealed partial class GitHubRepositoryReader
{
    private static readonly string[] ForkApprovalOrder =
        ["first_time_contributors_new_to_github", "first_time_contributors", "all_external_contributors"];

    public static int ForkApprovalRank(string? policy) => Array.IndexOf(ForkApprovalOrder, policy);

    private static async Task<CatalogVerdict> ReadActionsAssessmentAsync(CatalogCollection source, Uri repository, GitHubRepositoryTarget target,
        string? visibility, string check, JsonElement policy, IReadOnlyList<BranchRestrictionRead>? workflow)
    {
        var privateFork = check is "SC-15" or "SC-16" || check == "SC-17" && visibility == "private";
        if (check is "SC-15" or "SC-16" && visibility == "public")
            return CatalogVerdict.NotApplicable("PrivateForkPolicyDoesNotApplyToPublicRepository");
        if (check is "SC-15" or "SC-16" or "SC-17" && visibility is not ("private" or "public"))
            return CatalogVerdict.Unknown("RepositoryVisibilityOutsideForkPolicyModel");
        if (check == "SC-17" && Property(policy, privateFork ? "privateApproval" : "publicApproval").ValueKind == JsonValueKind.Undefined)
            return CatalogVerdict.NotApplicable("ApprovalPolicyNotSpecifiedForRepositoryVisibility");

        var org = new Uri(GitHubApi, "orgs/" + Uri.EscapeDataString(target.Owner));
        var repoPermissions = await Read(repository, "", "RepositoryActionsPermissions", ProjectActionsPermissions);
        var repoEnabled = ReadBoolean(Property(repoPermissions, "enabled"));
        if (repoEnabled == false)
            return Disabled();
        if (repoEnabled is null)
            return CatalogVerdict.Unknown("RepositoryActionsAvailabilityUnverified");
        var orgPermissions = await Read(org, "", "OrganizationActionsPermissions", ProjectActionsPermissions);
        var enabledRepos = ReadString(Property(orgPermissions, "enabled_repositories"));
        if (enabledRepos == "none")
            return Disabled();
        if (enabledRepos == "selected")
        {
            var included = await ReadActionsMembershipAsync(source, org, target);
            if (included == false)
                return Disabled();
            if (included is null)
                return CatalogVerdict.Unknown("SelectedRepositoryMembershipUnverified");
        }
        else if (enabledRepos != "all")
            return CatalogVerdict.Unknown("OrganizationActionsPolicyUnverified");

        switch (check)
        {
            case "SC-11":
            case "SC-12":
            {
                var repoPath = repository.AbsolutePath + "/actions/permissions/workflow";
                var orgPath = org.AbsolutePath + "/actions/permissions/workflow";
                var savedRepo = workflow?.FirstOrDefault(row => Matches(row, "RepositoryWorkflowPermissions", repoPath));
                var savedOrg = workflow?.FirstOrDefault(row => Matches(row, "OrganizationWorkflowPermissions", orgPath));
                JsonElement repoWorkflow, orgWorkflow;
                if (workflow?.Count == 2 && savedRepo is not null && savedOrg is not null)
                {
                    source.Evidence.Add(savedRepo);
                    source.Evidence.Add(savedOrg);
                    repoWorkflow = savedRepo.Fields;
                    orgWorkflow = savedOrg.Fields;
                }
                else
                {
                    repoWorkflow = await ReadWorkflow(repository, "RepositoryWorkflowPermissions");
                    orgWorkflow = await ReadWorkflow(org, "OrganizationWorkflowPermissions");
                }
                if (check == "SC-11")
                {
                    var repoDefault = ReadString(Property(repoWorkflow, "permissions"));
                    var orgDefault = ReadString(Property(orgWorkflow, "permissions"));
                    if (repoDefault is not ("read" or "write") || orgDefault is not ("read" or "write"))
                        return CatalogVerdict.Unknown("WorkflowDefaultPermissionsUnavailable");
                    var effective = repoDefault == "read" || orgDefault == "read" ? "read" : "write";
                    return CatalogVerdict.Compare(effective == policy.GetProperty("permissions").GetString(),
                        ToCatalogJson(new { Permissions = effective }));
                }
                return ComparePolicy(And(repoWorkflow, orgWorkflow, "canApproveReviews"),
                    policy.GetProperty("allowApproval").GetBoolean(), "WorkflowReviewPermissionUnavailable");
            }
            case "SC-13":
            {
                var repoMode = ReadString(Property(repoPermissions, "allowed_actions"));
                var orgMode = ReadString(Property(orgPermissions, "allowed_actions"));
                if (repoMode is not ("all" or "local_only" or "selected") || orgMode is not ("all" or "local_only" or "selected"))
                    return CatalogVerdict.Unknown("AllowedActionsModeUnavailable");
                if (repoMode != orgMode && repoMode != "all" && orgMode != "all")
                    return CatalogVerdict.Unknown("SelectedActionsInheritanceOutsideSupportedModel");
                var effective = repoMode == "all" ? orgMode : repoMode;
                var expected = policy.GetProperty("allowedActions").GetString();
                if (effective != "selected" || expected != effective)
                    return CatalogVerdict.Compare(effective == expected, ToCatalogJson(new { AllowedActions = effective }));
                var repoSelection = repoMode == "selected"
                    ? ParseSelection(await Read(repository, "/selected-actions", "RepositorySelectedActions", ProjectSelection)) : null;
                var orgSelection = orgMode == "selected"
                    ? ParseSelection(await Read(org, "/selected-actions", "OrganizationSelectedActions", ProjectSelection)) : null;
                if (repoMode == "selected" && repoSelection is null || orgMode == "selected" && orgSelection is null)
                    return CatalogVerdict.Unknown("SelectedActionsUnavailable");
                if (repoSelection is not null && orgSelection is not null
                    && !repoSelection.Patterns.SequenceEqual(orgSelection.Patterns, StringComparer.Ordinal))
                    return CatalogVerdict.Unknown("SelectedActionsPatternsCannotBeComparedAcrossLayers");
                var selected = repoSelection ?? orgSelection!;
                if (repoSelection is not null && orgSelection is not null)
                    selected = selected with
                    {
                        GitHubOwned = repoSelection.GitHubOwned && orgSelection.GitHubOwned,
                        Verified = repoSelection.Verified && orgSelection.Verified
                    };
                var expectedPatterns = policy.GetProperty("patternsAllowed").EnumerateArray().Select(value => value.GetString()!)
                    .Order(StringComparer.Ordinal);
                return CatalogVerdict.Compare(selected.GitHubOwned == policy.GetProperty("githubOwnedAllowed").GetBoolean()
                    && selected.Verified == policy.GetProperty("verifiedAllowed").GetBoolean()
                    && selected.Patterns.SequenceEqual(expectedPatterns, StringComparer.Ordinal), ToCatalogJson(selected));
            }
            case "SC-14":
            {
                var local = ReadBoolean(Property(repoPermissions, "sha_pinning_required"));
                var inherited = ReadBoolean(Property(orgPermissions, "sha_pinning_required"));
                bool? pinning = local == true || inherited == true ? true : local.HasValue && inherited.HasValue ? false : null;
                return ComparePolicy(pinning, true, "ActionsShaPinningUnavailable");
            }
            case "SC-15":
            case "SC-16":
            case "SC-17" when privateFork:
            {
                const string suffix = "/fork-pr-workflows-private-repos";
                const string execution = "run_workflows_from_fork_pull_requests";
                var local = await Read(repository, suffix, "RepositoryPrivateForkPolicy", ProjectPrivateFork);
                var upper = await Read(org, suffix, "OrganizationPrivateForkPolicy", ProjectPrivateFork);
                var runs = And(local, upper, execution);
                if (runs == false)
                    return CatalogVerdict.NotApplicable("PrivateForkWorkflowsDisabled");
                if (runs is null)
                    return CatalogVerdict.Unknown("PrivateForkWorkflowExecutionUnverified");
                var (field, expected) = check switch
                {
                    "SC-15" => ("send_secrets_and_variables", "allowSecrets"),
                    "SC-16" => ("send_write_tokens_to_workflows", "allowWriteToken"),
                    _ => ("require_approval_for_fork_pr_workflows", "privateApproval")
                };
                var observed = And(local, upper, field);
                if (check == "SC-17")
                {
                    var repoApproval = ReadBoolean(Property(local, field));
                    var orgApproval = ReadBoolean(Property(upper, field));
                    observed = repoApproval == true || orgApproval == true ? true
                        : repoApproval.HasValue && orgApproval.HasValue ? false : null;
                }
                return ComparePolicy(observed, policy.GetProperty(expected).GetBoolean(), "PrivateForkPolicySettingUnverified");
            }
            case "SC-17":
            {
                const string suffix = "/fork-pr-contributor-approval";
                var local = await Read(repository, suffix, "RepositoryPublicForkPolicy", ProjectPublicFork);
                var upper = await Read(org, suffix, "OrganizationPublicForkPolicy", ProjectPublicFork);
                var repoLevel = ForkApprovalRank(ReadString(Property(local, "approval_policy")));
                var orgLevel = ForkApprovalRank(ReadString(Property(upper, "approval_policy")));
                if (repoLevel < 0 || orgLevel < 0)
                    return CatalogVerdict.Unknown("PublicForkApprovalPolicyUnverified");
                var effective = Math.Max(repoLevel, orgLevel);
                var requested = ForkApprovalRank(policy.GetProperty("publicApproval").GetString());
                return CatalogVerdict.Compare(effective >= requested, ToCatalogJson(new { ApprovalPolicy = ForkApprovalOrder[effective] }));
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(check));
        }

        CatalogVerdict Disabled() => ReadBoolean(Property(policy, "allowDisabled")) switch
        {
            true => CatalogVerdict.NotApplicable("ActionsDisabledByPolicy"),
            false => CatalogVerdict.Compare(false, ToCatalogJson(new { Enabled = false })),
            _ => CatalogVerdict.Unknown("PolicyDoesNotSpecifyWhetherActionsMayBeDisabled")
        };

        static bool Matches(BranchRestrictionRead row, string kind, string path) =>
            row.Source == kind && row.Reference == path && row.ReadStatus == "Succeeded" && row.HttpStatus == 200
            && ReadString(Property(row.Fields, "permissions")) is "read" or "write"
            && ReadBoolean(Property(row.Fields, "canApproveReviews")).HasValue;

        async Task<JsonElement> ReadWorkflow(Uri root, string kind)
        {
            await Read(root, "/workflow", kind, ProjectWorkflowPermissions);
            return source.Evidence[^1].Fields;
        }

        async Task<JsonElement> Read(Uri root, string suffix, string kind, Func<JsonElement, object> project)
        {
            var read = await source.Read(new Uri(root.AbsoluteUri + "/actions/permissions" + suffix));
            var value = read.Data.ValueKind == JsonValueKind.Object ? read.Data : default;
            source.Add(kind, read, project(value), value.ValueKind == JsonValueKind.Object ? null : "ActionsPolicyUnavailable");
            return value;
        }
    }

    private static async Task<bool?> ReadActionsMembershipAsync(CatalogCollection source, Uri org, GitHubRepositoryTarget target)
    {
        const string suffix = "/actions/permissions/repositories";
        var first = new Uri(org.AbsoluteUri + suffix + "?per_page=100");
        var numeric = $"/organizations/{target.OwnerId}{suffix}";
        var seen = new HashSet<long>();
        var pageNumber = 0;
        int? expected = null;
        var complete = true;
        for (Uri? page = first; page is not null;)
        {
            var read = await source.Read(page);
            var rows = Property(read.Data, "repositories");
            var count = Property(read.Data, "total_count");
            int? total = count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n >= 0 ? n : null;
            complete &= total.HasValue && (expected is null || expected == total);
            expected ??= total;
            var found = false;
            if (rows.ValueKind == JsonValueKind.Array)
                foreach (var row in rows.EnumerateArray())
                {
                    var id = CatalogId(row, "id");
                    if (id == target.RepositoryId)
                        found = true;
                    complete &= id is long valid && seen.Add(valid);
                }
            else
                complete = false;

            var validLink = TryReadNextPage(read.Links, first.AbsolutePath, numeric, ++pageNumber, out var next);
            var finished = next is null && validLink && complete && seen.Count == expected;
            source.Add("OrganizationSelectedRepositories", read, new { target.RepositoryId, Found = found,
                Total = total, Seen = seen.Count }, found || finished || validLink && next is not null && complete
                ? null : "SelectedRepositoryInventoryIncomplete");
            if (found) return true;
            if (!validLink || next is null || rows.ValueKind != JsonValueKind.Array)
                return finished ? false : null;
            page = next;
        }
        return null;
    }

    private static CatalogVerdict ComparePolicy(bool? value, bool expected, string limitation) => value.HasValue
        ? CatalogVerdict.Compare(value.Value == expected, ToCatalogJson(value.Value)) : CatalogVerdict.Unknown(limitation);

    private static bool? And(JsonElement local, JsonElement upper, string field)
    {
        var repo = ReadBoolean(Property(local, field));
        var org = ReadBoolean(Property(upper, field));
        return repo == false || org == false ? false : repo == true && org == true ? true : null;
    }

    private static object ProjectActionsPermissions(JsonElement value) => new
    {
        Enabled = ReadBoolean(Property(value, "enabled")),
        EnabledRepositories = ReadString(Property(value, "enabled_repositories")),
        AllowedActions = ReadString(Property(value, "allowed_actions")),
        ShaPinningRequired = ReadBoolean(Property(value, "sha_pinning_required"))
    };

    private static object ProjectWorkflowPermissions(JsonElement value) => new
    {
        Permissions = ReadString(Property(value, "default_workflow_permissions")),
        CanApproveReviews = ReadBoolean(Property(value, "can_approve_pull_request_reviews"))
    };

    private static object ProjectPrivateFork(JsonElement value) => new
    {
        Run = ReadBoolean(Property(value, "run_workflows_from_fork_pull_requests")),
        SendSecrets = ReadBoolean(Property(value, "send_secrets_and_variables")),
        SendWriteTokens = ReadBoolean(Property(value, "send_write_tokens_to_workflows")),
        RequireApproval = ReadBoolean(Property(value, "require_approval_for_fork_pr_workflows"))
    };

    private static object ProjectPublicFork(JsonElement value) => new { ApprovalPolicy = ReadString(Property(value, "approval_policy")) };
    private static object ProjectSelection(JsonElement value) => new { Selection = ParseSelection(value) };

    private static ActionSelection? ParseSelection(JsonElement value)
    {
        var owned = ReadBoolean(Property(value, "github_owned_allowed"));
        var verified = ReadBoolean(Property(value, "verified_allowed"));
        var patterns = Property(value, "patterns_allowed");
        if (owned is not bool githubOwned || verified is not bool verifiedAllowed || patterns.ValueKind != JsonValueKind.Array)
            return null;
        var parsed = patterns.EnumerateArray().Select(ReadString).ToArray();
        return parsed.Any(string.IsNullOrWhiteSpace) ? null
            : new(githubOwned, verifiedAllowed, parsed.Select(pattern => pattern!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    private sealed record ActionSelection(bool GitHubOwned, bool Verified, string[] Patterns);
}
