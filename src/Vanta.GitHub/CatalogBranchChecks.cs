using System.Net;
using System.Text.Json;

namespace Vanta.GitHub;

public sealed partial class GitHubRepositoryReader
{
    public async Task<RepositoryReadResult> RunCatalogBranchCheckAsync(GitHubRepositoryTarget target, string reference,
        string check, JsonElement requirement, GitHubReadSession session, CancellationToken token)
    {
        var ruleType = CatalogBranchRuleType(check);
        var before = await ReadBranchObservationAsync(target, session, reference, token);
        if (before.Verification is not RepositoryReadResult.VerifiedBranch branch)
            return before.Verification;

        var scope = new GitHubBranchScope(target.RepositoryId, target.OwnerId, branch.Reference);
        var policyContexts = check == "SC-06" ? requirement.GetProperty("checks").EnumerateArray()
            .Select(item => item.GetProperty("context").GetString()!).ToHashSet(StringComparer.Ordinal) : null;
        var (inventory, pages) = await ReadRulesForVerifiedBranchAsync(target, scope, session, token,
            ReviewProjection.None, catalogCheck: check, policyContexts: policyContexts);
        if (inventory.CoverageFailure is { Reason: RepositoryReadFailure.RateLimited } rate)
            return rate;
        var relevant = inventory.Rules.Where(rule => rule.Type == ruleType).ToArray();
        var rulesComplete = inventory.CoverageFailure is null;
        var reads = pages.Select(page => SourceRead("Rulesets", page, CatalogRuleEvidence(page, ruleType),
            page.Failure?.Reason.ToString(), inventory.CoverageFailure?.Reason.ToString())).ToList();
        reads.Add(SourceRead("Branch", before.Read!, new { scope.Reference, before.Protected, before.ClassicProtectionEnabled }, null));
        var observedReads = new List<GitHubEvidenceRead>(pages);
        var rulesValues = new List<BranchControl>();
        if (check is "SC-04" or "SC-09")
            rulesValues.Add(new(relevant.Length != 0, []));
        else
        {
            var details = new List<(AppliedBranchRule Rule, BranchControl Value)>();
            foreach (var applied in relevant.OrderBy(rule => rule.RulesetId))
            {
                var (detail, read) = await ReadRulesetDetailAsync(target, applied.RulesetId, session, token);
                observedReads.Add(read);
                if (read.Failure is { Reason: RepositoryReadFailure.RateLimited } detailRate)
                    return detailRate;
                var definition = detail?.Rules.ValueKind == JsonValueKind.Array
                    ? detail.Rules.EnumerateArray().Where(rule => ReadString(Property(rule, "type")) == ruleType).ToArray() : [];
                var bound = detail?.Id == applied.RulesetId && detail.Target == "branch" && detail.Enforcement == "active"
                    && detail.SourceType == applied.SourceType
                    && string.Equals(detail.Source, applied.Source, StringComparison.OrdinalIgnoreCase) && definition.Length == 1;
                var parameters = bound ? Property(definition[0], "parameters") : default;
                var value = ReadCatalogRuleParameters(check, parameters);
                var matches = bound && applied.CatalogParameterKey == CatalogParameterKey(check, value, policyContexts);
                var limitation = !bound ? "RulesetDetailUnverified"
                    : !matches ? "RulesetChangedDuringCollection" : value.Complete(policyContexts) ? null : "RulesetSettingUnavailable";
                reads.Add(SourceRead("RulesetDetails", read, new
                {
                    applied.RulesetId, applied.SourceType, applied.Source, value.Enabled, value.Checks
                }, read.Failure?.Reason.ToString(), limitation));
                rulesComplete &= limitation is null;
                if (matches)
                    details.Add((applied, value));
            }
            if (relevant.Length > 0)
            {
                var (confirmation, confirmedPages) = await ReadRulesForVerifiedBranchAsync(target, scope, session, token,
                    ReviewProjection.None, catalogCheck: check, policyContexts: policyContexts);
                if (confirmation.CoverageFailure is { Reason: RepositoryReadFailure.RateLimited } confirmRate)
                    return confirmRate;
                var confirmed = confirmation.Rules.Where(rule => rule.Type == ruleType).ToHashSet();
                var stable = confirmation.CoverageFailure is null && confirmed.SetEquals(relevant);
                rulesComplete &= stable;
                if (confirmation.CoverageFailure is null)
                    rulesValues.AddRange(details.Where(detail => confirmed.Contains(detail.Rule)).Select(detail => detail.Value));
                observedReads.AddRange(confirmedPages);
                reads.AddRange(confirmedPages.Select(page => SourceRead("Rulesets", page,
                    CatalogRuleEvidence(page, ruleType), page.Failure?.Reason.ToString(),
                    stable ? null : "RulesetChangedDuringCollection")));
            }
        }

        var (classic, classicError, classicRead) = await ReadClassicAsync(target, scope, session, token);
        if (classicError is { Reason: RepositoryReadFailure.RateLimited } classicRate)
            return classicRate;
        var classicValue = check switch
        {
            "SC-04" => new BranchControl(!ReadBoolean(Property(classic?.AllowDeletions ?? default, "enabled")), []),
            "SC-07" or "SC-08" => new(classic?.PullRequestReviews.ValueKind == JsonValueKind.Null ? false
                : ReadBoolean(Property(classic?.PullRequestReviews ?? default,
                    check == "SC-07" ? "dismiss_stale_reviews" : "require_last_push_approval")), []),
            _ => new(null, [])
        };
        if (classic is not null && check is "SC-05" or "SC-06" or "SC-09")
        {
            var suffix = check == "SC-09" ? "required_signatures" : "required_status_checks";
            var uri = new Uri(BranchUri(target, reference[BranchReferencePrefix.Length..]).AbsoluteUri + "/protection/" + suffix);
            if (check != "SC-09" && classic.RequiredStatusChecks.ValueKind == JsonValueKind.Null)
                classicValue = new(false, []);
            else
            {
                var (body, failure, _, collected, http) = await ReadJsonAsync<CatalogClassicSettings>(uri, session, token);
                if (failure is { Reason: RepositoryReadFailure.RateLimited } settingLimit)
                    return settingLimit;
                reads.Add(SourceRead("ClassicProtection", classicRead, new { Present = true,
                    RequiredStatusChecksState = classic.RequiredStatusChecks.ValueKind.ToString() }, null));
                classicRead = new(uri.AbsolutePath, collected, [], http, failure);
                classicValue = check == "SC-09" ? new(ReadBoolean(body?.Enabled ?? default), [])
                    : ReadChecks(body?.Checks ?? default, body?.Contexts ?? default, "app_id");
                classicError = failure;
            }
        }

        var after = await ReadBranchObservationAsync(target, session, branch.Reference, token);
        if (after.Verification is not RepositoryReadResult.VerifiedBranch)
            return after.Verification;
        if (classic is null && classicError?.StatusCode == HttpStatusCode.NotFound
            && (before.ClassicProtectionEnabled == false && after.ClassicProtectionEnabled == false
                || rulesComplete && ConfirmsClassicAbsence(classicError, before, after, inventory)))
            classicValue = new(false, []);
        var changed = ProtectionChanged(before, after);
        var classicComplete = !changed && classicValue.Complete(policyContexts);
        reads.Add(SourceRead("ClassicProtection", classicRead, new { classicValue.Enabled, classicValue.Checks },
            classicRead.Failure?.Reason.ToString(), changed ? "BranchProtectionChangedDuringCollection"
                : classicComplete ? null : "ClassicSettingUnavailable"));
        reads.Add(SourceRead("Branch", after.Read!, new { scope.Reference, after.Protected, after.ClassicProtectionEnabled }, null));

        var complete = rulesComplete && classicComplete;
        var values = changed ? rulesValues.ToArray() : rulesValues.Append(classicValue).ToArray();
        bool? satisfied;
        JsonElement? observed;
        if (check is "SC-05" or "SC-06")
        {
            var entries = values.SelectMany(value => value.Checks).Distinct().ToArray();
            if (check == "SC-05")
            {
                var contexts = entries.Select(entry => entry.Context).ToHashSet(StringComparer.Ordinal);
                satisfied = requirement.GetProperty("contexts").EnumerateArray().All(item => contexts.Contains(item.GetString()!))
                    ? true : complete ? false : null;
            }
            else
            {
                var decision = CheckApps(requirement, entries);
                satisfied = complete ? decision : null;
                complete &= decision.HasValue;
            }
            observed = JsonSerializer.SerializeToElement(entries, JsonSerializerOptions.Web);
        }
        else
        {
            satisfied = values.Any(value => value.Enabled == true) ? true : complete ? false : null;
            observed = satisfied is { } known ? JsonSerializer.SerializeToElement(known) : null;
        }

        var verdict = RequirementVerdict(satisfied);
        return new RepositoryReadResult.CatalogRun(check, scope, verdict, complete, requirement, observed, reads,
            RetryableFailure(verdict, inventory.CoverageFailure, classicError, observedReads));
    }

    private static string CatalogBranchRuleType(string check) => check switch
    {
        "SC-04" => "deletion",
        "SC-05" or "SC-06" => "required_status_checks",
        "SC-07" or "SC-08" => "pull_request",
        "SC-09" => "required_signatures",
        _ => throw new ArgumentOutOfRangeException(nameof(check))
    };

    private static BranchControl ReadCatalogRuleParameters(string check, JsonElement parameters) => check switch
    {
        "SC-05" or "SC-06" => ReadChecks(Property(parameters, "required_status_checks"), default, "integration_id"),
        "SC-07" => new(ReadBoolean(Property(parameters, "dismiss_stale_reviews_on_push")), []),
        "SC-08" => new(ReadBoolean(Property(parameters, "require_last_push_approval")), []),
        _ => new(null, [])
    };

    private static string? CatalogParameterKey(string check, BranchControl value, HashSet<string>? policyContexts) => check switch
    {
        "SC-05" => JsonSerializer.Serialize(new { value.Enabled, Contexts = value.Checks.Select(item => item.Context)
            .Distinct().Order(StringComparer.Ordinal) }),
        "SC-06" => JsonSerializer.Serialize(new { CompleteInventory = value.Enabled.HasValue, Checks = value.Checks.Where(item => policyContexts!.Contains(item.Context)).Distinct()
            .OrderBy(item => item.Context, StringComparer.Ordinal).ThenBy(item => item.AppId) }),
        _ => value.Enabled is { } enabled ? JsonSerializer.Serialize(enabled) : null
    };

    private static object CatalogRuleEvidence(GitHubEvidenceRead page, string ruleType) =>
        page.Rules.Where(rule => rule.Type == ruleType).Select(rule => new
        {
            rule.Type, rule.RulesetId, rule.SourceType, rule.Source, rule.RequiredApprovingReviewCount,
            Parameters = rule.CatalogParameterKey is { } key ? JsonSerializer.Deserialize<JsonElement>(key) : (JsonElement?)null
        }).ToArray();

    private static bool? CheckApps(JsonElement requirement, StatusCheck[] observed)
    {
        var matches = true;
        foreach (var expected in requirement.GetProperty("checks").EnumerateArray())
        {
            var context = expected.GetProperty("context").GetString();
            var app = expected.GetProperty("appId").GetInt64();
            var actual = observed.Where(item => item.Context == context && item.AppId > 0)
                .Select(item => item.AppId).Distinct().ToArray();
            if (actual.Length > 1)
                return null;
            matches &= actual.Length == 1 && actual[0] == app;
        }
        return matches;
    }

    private static BranchControl ReadChecks(JsonElement checks, JsonElement contexts, string appField)
    {
        var result = new List<StatusCheck>();
        var complete = checks.ValueKind == JsonValueKind.Array || contexts.ValueKind == JsonValueKind.Array;
        if (checks.ValueKind == JsonValueKind.Array)
        {
            foreach (var check in checks.EnumerateArray())
            {
                var context = ReadString(Property(check, "context"));
                var app = Property(check, appField);
                if (string.IsNullOrWhiteSpace(context))
                {
                    complete = false;
                    continue;
                }
                var appId = app.ValueKind == JsonValueKind.Number && app.TryGetInt64(out var number) && number is -1 or > 0
                    ? number : app.ValueKind == JsonValueKind.Null ? -1 : (long?)null;
                result.Add(new(context, appId));
            }
        }
        if (contexts.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in contexts.EnumerateArray())
            {
                var context = ReadString(entry);
                if (string.IsNullOrWhiteSpace(context))
                    complete = false;
                else if (result.All(item => item.Context != context))
                    result.Add(new(context, null));
            }
        }
        return new(complete ? result.Count > 0 : null, result.ToArray());
    }

    private sealed record CatalogClassicSettings(JsonElement Enabled, JsonElement Checks, JsonElement Contexts);
    private sealed record StatusCheck(string Context, long? AppId);
    private sealed record BranchControl(bool? Enabled, StatusCheck[] Checks)
    {
        public bool Complete(HashSet<string>? policyContexts) => Enabled.HasValue && (policyContexts is null
            || Checks.All(item => item.AppId.HasValue || !policyContexts.Contains(item.Context)));
    }
}
