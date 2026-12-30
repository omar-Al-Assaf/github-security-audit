using System.Net;
using System.Text.Json;
using Vanta.GitHub;

namespace Vanta.GitHub.Tests;

public sealed class CatalogRepositoryChecksTests
{
    private const string Repository = "/repos/test-org/test-repo";
    private const string Organization = "/orgs/test-org";
    private const string Branch = "refs/heads/main";

    [Theory]
    [InlineData("SC-11", "inherited", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-11", "weak", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-11", "disabled", ApprovalCheckVerdict.NotApplicable, true)]
    [InlineData("SC-12", "inherited", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-12", "weak", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-13", "selected", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-13", "selectedConflict", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-14", "inherited", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-14", "hidden", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-15", "weak", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-15", "public", ApprovalCheckVerdict.NotApplicable, true)]
    [InlineData("SC-16", "inherited", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-16", "forkDisabled", ApprovalCheckVerdict.NotApplicable, true)]
    [InlineData("SC-17", "public", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-17", "weak", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-17", "internal", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-18", "approvedUnknown", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-18", "unknown", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-11", "membershipIncluded", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-11", "membershipExcluded", ApprovalCheckVerdict.NotApplicable, true)]
    [InlineData("SC-11", "membershipPartial", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-11", "membershipForbidden", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-18", "paged", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-18", "approved", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-18", "partial", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-18", "partialViolation", ApprovalCheckVerdict.Violated, false)]
    [InlineData("SC-18", "rateLimitedAfterViolation", ApprovalCheckVerdict.Violated, false)]
    [InlineData("SC-19", "visibilityChanged", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-21", "featureChanged", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-22", "featureChanged", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-19", "public", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-19", "private", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-20", "weak", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-20", "secure", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-20", "hidden", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-21", "enabled", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-21", "hidden", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-22", "disabled", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-23", "old", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-23", "fresh", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-23", "disabled", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-24", "irrelevant", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-24", "irrelevantOnFailure", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-24", "ambiguous", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-24", "fresh", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-24", "warning", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-24", "unknownWarning", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-24", "tie", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-24", "tieLowerIdFailed", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-24", "olderTie", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-24", "old", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-24", "failed", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-24", "wrongTarget", ApprovalCheckVerdict.Violated, true)]
    public async Task EvaluatesTheExactPolicyAndMinimizesEvidence(string check, string scenario,
        ApprovalCheckVerdict verdict, bool complete)
    {
        using var policy = JsonDocument.Parse(Requirement(check));
        using var handler = new GitHubFixture(check, scenario);
        using var http = new HttpClient(handler);
        var target = new GitHubRepositoryTarget("test-org", "test-repo", 45, 54);
        var reference = check == "SC-24" ? Branch : "repository";
        var session = new GitHubReadSession("fixture");
        var result = Assert.IsType<RepositoryReadResult.CatalogRun>(await new GitHubRepositoryReader(http)
            .RunCatalogRepositoryCheckAsync(target, reference, check, policy.RootElement, session, default));
        Assert.Equal(verdict, result.Verdict);
        Assert.Equal(complete, result.Complete);
        Assert.Equal(new GitHubBranchScope(45, 54, reference), result.Scope);
        Assert.True(JsonElement.DeepEquals(policy.RootElement, result.Expected));
        Assert.DoesNotContain("example-key-data", JsonSerializer.Serialize(result.Evidence));
        Assert.DoesNotContain("example-hook-secret", JsonSerializer.Serialize(result.Evidence));
        Assert.DoesNotContain("receiver.example", JsonSerializer.Serialize(result.Evidence));
        Assert.DoesNotContain("example-analysis-error", JsonSerializer.Serialize(result.Evidence));
        Assert.DoesNotContain("example-alert-payload", JsonSerializer.Serialize(result.Evidence));
        if (scenario == "paged")
            Assert.Contains(handler.Reads, uri => uri.Query.Contains("page=2", StringComparison.Ordinal));
        if (scenario is "partial" or "partialViolation")
            Assert.Contains(result.Evidence, read => read.Source == "DeployKeys");
        if (scenario == "rateLimitedAfterViolation")
        {
            Assert.Equal(RepositoryReadFailure.RateLimited, session.RateLimit?.Reason);
            Assert.Null(result.RetryableCoverageFailure);
            Assert.Equal(3, handler.Reads.Count);
            Assert.Contains("page=2", handler.Reads[^1].Query);
        }
        if (scenario is "visibilityChanged" or "featureChanged")
        {
            var confirmation = Assert.Single(result.Evidence, read => read.Source == "RepositoryConfirmation");
            Assert.Equal(Repository, confirmation.Reference);
            Assert.Equal(scenario == "visibilityChanged" ? "public" : "private",
                confirmation.Fields.GetProperty("visibility").GetString());
            if (scenario == "featureChanged")
                Assert.Equal("disabled", confirmation.Fields.GetProperty("observed").GetString());
            Assert.Equal(scenario == "featureChanged" ? "enabled" : "private",
                Assert.Single(result.Evidence, r => r.Source == "RepositoryIdentity").Fields.GetProperty("observed").GetString());
        }
        if (check == "SC-24" && scenario is "fresh" or "warning" or "unknownWarning")
        {
            Assert.DoesNotContain("private-warning", JsonSerializer.Serialize(result));
            var expected = scenario == "unknownWarning" ? JsonValueKind.Null :
                scenario == "warning" ? JsonValueKind.True : JsonValueKind.False;
            Assert.Equal(expected, result.Observed!.Value.GetProperty("warningPresent").ValueKind);
            Assert.Equal(expected, Assert.Single(result.Evidence, e => e.Source == "CodeScanningAnalyses")
                .Fields.GetProperty("items")[0].GetProperty("warningPresent").ValueKind);
        }
        if (scenario is "tie" or "tieLowerIdFailed")
        {
            Assert.Equal("ConflictingLatestAnalyses", result.Limitation);
            var analyses = Assert.Single(result.Evidence, r => r.Source == "CodeScanningAnalyses").Fields.GetProperty("items");
            Assert.Equal(new[] { 6, 7 }, analyses.EnumerateArray().Select(a => a.GetProperty("id").GetInt32()).Order());
            Assert.Equal(1, analyses.EnumerateArray().Count(a => a.GetProperty("errorPresent").GetBoolean()));
        }
        if (scenario == "olderTie")
            Assert.Equal(8, result.Observed!.Value.GetProperty("id").GetInt64());
        if (scenario == "failed")
        {
            var observed = result.Observed!.Value;
            Assert.Equal(7, observed.GetProperty("id").GetInt64());
            Assert.True(observed.GetProperty("failed").GetBoolean());
            Assert.Equal(6, observed.GetProperty("latestSuccess").GetProperty("id").GetInt64());
        }
        if (check == "SC-24")
        {
            Assert.Equal(new[] { Repository, Repository + "/branches/main", Repository + "/code-scanning/analyses",
                Repository, Repository + "/branches/main" }, handler.Reads.Select(uri => uri.AbsolutePath));
            Assert.Contains(handler.Reads, uri => Uri.UnescapeDataString(uri.Query).Contains("ref=" + Branch, StringComparison.Ordinal));
        }
        else
            Assert.DoesNotContain(handler.Reads, uri => uri.AbsolutePath.Contains("/branches/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SC-23", "after=opaque%2Bcursor%3D", true)]
    [InlineData("SC-23", "page=2", true)]
    [InlineData("SC-24", "ref=refs/heads/main&page=2", true)]
    [InlineData("SC-24", "ref=refs/heads/another&page=2", false)]
    [InlineData("SC-24", "page=2", false)]
    [InlineData("SC-23", "page=3", false)]
    [InlineData("SC-23", "after=opaque&after=other", false)]
    [InlineData("SC-23", "after=opaque&page=2", false)]
    [InlineData("SC-23", "after=", false)]
    [InlineData("SC-23", "after=opaque&state=fixed", false)]
    [InlineData("SC-18", "after=opaque", false)]
    [InlineData("SC-18", "page=2&page=3", false)]
    [InlineData("SC-18", "page=2&per_page=50", false)]
    [InlineData("SC-18", "page=3", false)]
    public async Task InventoryRequiresAnUnambiguousContinuationForTheSameQuery(string check, string selector, bool valid)
    {
        using var policy = JsonDocument.Parse(Requirement(check));
        using var handler = new GitHubFixture(check, "continuation", selector);
        using var http = new HttpClient(handler);
        var run = Assert.IsType<RepositoryReadResult.CatalogRun>(await new GitHubRepositoryReader(http)
            .RunCatalogRepositoryCheckAsync(new("test-org", "test-repo", 45, 54), check == "SC-24" ? Branch : "repository",
                check, policy.RootElement, new("fixture"), default));
        Assert.Equal(valid ? ApprovalCheckVerdict.Violated : ApprovalCheckVerdict.Inconclusive, run.Verdict);
        Assert.Equal(valid, run.Complete);
        Assert.Equal(valid ? 2 : 1, handler.Reads.Count(u => u.Query.StartsWith("?per_page=", StringComparison.Ordinal)));
        Assert.DoesNotContain("opaque", JsonSerializer.Serialize(run.Evidence));
        if (!valid)
            Assert.Contains(run.Evidence, read => read.CoverageLimitation == "InvalidInventoryContinuation");
        else if (check == "SC-24")
            Assert.True(run.Observed!.Value.GetProperty("failed").GetBoolean());
        else
            Assert.Equal(101, Assert.Single(run.Observed!.Value.GetProperty("violatingIds").EnumerateArray()).GetInt32());
    }

    [Theory]
    [InlineData("after=opaque", "after=opaque")]
    [InlineData("after=opaque", "page=3")]
    [InlineData("page=2", "after=opaque")]
    public async Task RepeatedOrSwitchedContinuationsKeepOnlyTheProvenDependabotViolation(string first, string next)
    {
        using var policy = JsonDocument.Parse(Requirement("SC-23"));
        using var handler = new GitHubFixture("SC-23", "continuation", first, next);
        using var http = new HttpClient(handler);
        var run = Assert.IsType<RepositoryReadResult.CatalogRun>(await new GitHubRepositoryReader(http)
            .RunCatalogRepositoryCheckAsync(new("test-org", "test-repo", 45, 54), "repository",
                "SC-23", policy.RootElement, new("fixture"), default));
        Assert.False(run.Complete);
        Assert.Equal(ApprovalCheckVerdict.Violated, run.Verdict);
        Assert.Equal(101, Assert.Single(run.Observed!.Value.GetProperty("violatingIds").EnumerateArray()).GetInt32());
        Assert.Equal(2, handler.Reads.Count(u => u.AbsolutePath.EndsWith("/alerts", StringComparison.Ordinal)));
        Assert.DoesNotContain("opaque", JsonSerializer.Serialize(run.Evidence));
    }

    [Theory]
    [InlineData("invalidDefault", RepositoryReadFailure.InvalidResponse)]
    [InlineData("changedOwner", RepositoryReadFailure.OwnerIdMismatch)]
    [InlineData("lostDefault", RepositoryReadFailure.ConflictingEvidence)]
    [InlineData("lostBranch", RepositoryReadFailure.ConflictingEvidence)]
    public async Task CodeScanningRequiresAVerifiedTargetOnBothSides(string scenario, RepositoryReadFailure reason)
    {
        using var policy = JsonDocument.Parse(Requirement("SC-24"));
        using var http = new HttpClient(new GitHubFixture("SC-24", scenario));
        var result = await new GitHubRepositoryReader(http).RunCatalogRepositoryCheckAsync(
            new("test-org", "test-repo", 45, 54), Branch, "SC-24", policy.RootElement, new("fixture"), default);
        Assert.Equal(reason, Assert.IsType<RepositoryReadResult.Rejected>(result).Reason);
    }

    private static string Requirement(string check) => check switch
    {
        "SC-11" => """{"permissions":"read","allowDisabled":true}""",
        "SC-12" => """{"allowApproval":false}""",
        "SC-13" => """{"allowedActions":"selected","githubOwnedAllowed":true,"verifiedAllowed":false,"patternsAllowed":["trusted/actions@*"]}""",
        "SC-14" => """{"requireShaPinning":true}""",
        "SC-15" => """{"allowSecrets":false}""",
        "SC-16" => """{"allowWriteToken":false}""",
        "SC-17" => """{"publicApproval":"first_time_contributors","privateApproval":true}""",
        "SC-18" => """{"approvedWriteKeyIds":[40]}""",
        "SC-19" => """{"visibility":"private"}""",
        "SC-20" => """{"requireSecureTransport":true}""",
        "SC-21" or "SC-22" => """{"enabled":true}""",
        "SC-23" => """{"maxAgeDays":{"high":7},"states":["open"]}""",
        "SC-24" => """{"toolName":"CodeQL","category":"/language:csharp","maxAgeDays":7}""",
        _ => throw new ArgumentOutOfRangeException(nameof(check))
    };

    private sealed class GitHubFixture(string check, string scenario, string? continuation = null, string? following = null)
        : HttpMessageHandler
    {
        private readonly DateTimeOffset collected = DateTimeOffset.UtcNow;
        public List<Uri> Reads { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("fixture", request.Headers.Authorization?.Parameter);
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Reads.Add(uri);
            Assert.Equal("api.github.com", uri.Host);
            if (check != "SC-24" || uri.AbsolutePath.EndsWith("/code-scanning/analyses", StringComparison.Ordinal))
                Assert.Equal("2026-03-10", Assert.Single(request.Headers.GetValues("X-GitHub-Api-Version")));
            var response = uri.AbsolutePath switch
            {
                Repository when scenario == "changedOwner" && Reads.Count > 1 => Json(new { id = 45, owner = new { id = 55 } }),
                Repository + "/branches/main" when scenario == "lostBranch" && Reads.Count > 2 => new(HttpStatusCode.NotFound),
                Repository => Json(new
                {
                    id = 45, owner = new { id = 54 }, visibility = scenario is "public" or "internal" ? scenario :
                        scenario == "visibilityChanged" && Reads.Count > 1 ? "public" : "private",
                    default_branch = scenario == "invalidDefault" || scenario == "lostDefault" && Reads.Count > 1 ? "" : "main",
                    security_and_analysis = scenario == "hidden" ? null : new
                    {
                        secret_scanning = new { status = scenario == "featureChanged" && Reads.Count > 1 ? "disabled" : "enabled" },
                        secret_scanning_push_protection = new { status = scenario == "disabled" || scenario == "featureChanged" && Reads.Count > 1 ? "disabled" : "enabled" }
                    }
                }),
                Repository + "/branches/main" => Json(new { name = "main" }),
                Repository + "/actions/permissions" => Json(new
                {
                    enabled = scenario != "disabled", allowed_actions = check == "SC-13" ? "selected" : "all",
                    sha_pinning_required = scenario == "hidden" ? (bool?)null : false
                }),
                Organization + "/actions/permissions" => Json(new
                {
                    enabled_repositories = scenario.StartsWith("membership") ? "selected" : "all", allowed_actions = scenario == "selectedConflict" ? "selected" : "all",
                    sha_pinning_required = scenario == "hidden" ? (bool?)null : true
                }),
                Repository + "/actions/permissions/workflow" => Json(new
                {
                    default_workflow_permissions = "write", can_approve_pull_request_reviews = true
                }),
                Organization + "/actions/permissions/workflow" => Json(new
                {
                    default_workflow_permissions = scenario == "weak" ? "write" : "read",
                    can_approve_pull_request_reviews = scenario == "weak"
                }),
                Repository + "/actions/permissions/selected-actions" => Selection("trusted/actions@*"),
                Organization + "/actions/permissions/selected-actions" => Selection("different/actions@*"),
                Repository + "/actions/permissions/fork-pr-workflows-private-repos" => Fork(true),
                Organization + "/actions/permissions/fork-pr-workflows-private-repos" => Fork(false),
                Repository + "/actions/permissions/fork-pr-contributor-approval" => Json(new { approval_policy = "first_time_contributors_new_to_github" }),
                Organization + "/actions/permissions/fork-pr-contributor-approval" => Json(new { approval_policy = "all_external_contributors" }),
                Organization + "/actions/permissions/repositories" when scenario == "membershipForbidden" => new(HttpStatusCode.Forbidden),
                Organization + "/actions/permissions/repositories" when uri.Query.Contains("page=2") =>
                    Json(new { total_count = 2, repositories = new[] { new { id = 45 } } }),
                Organization + "/actions/permissions/repositories" => MembershipPage(),
                Repository + "/keys" when scenario is "approvedUnknown" or "unknown" =>
                    Json(new[] { new { id = scenario == "approvedUnknown" ? 40 : 41 } }),
                Repository + "/keys" => Keys(uri),
                Repository + "/hooks" when scenario == "hidden" => new(HttpStatusCode.Forbidden),
                Repository + "/hooks" => Json(new[]
                {
                    new { id = 60, active = true, config = new { url = "https://receiver.example/path?secret=example-hook-secret",
                        insecure_ssl = scenario == "weak" ? "1" : "0", secret = "example-hook-secret" } }
                }),
                Repository + "/vulnerability-alerts" => new(scenario == "disabled" ? HttpStatusCode.NotFound : HttpStatusCode.NoContent),
                Repository + "/code-scanning/analyses" when continuation is not null =>
                    Json(uri.Query.Contains(continuation) ? new[] { Analysis(10, -1, "failed") } : Array.Empty<object>()),
                Repository + "/dependabot/alerts" when continuation is not null => Json(
                    (uri.Query.Contains(continuation) ? new[] { 101 } : Enumerable.Range(1, 100)).Select(number =>
                        new { number, state = "open", created_at = collected.AddDays(number == 101 ? -20 : -1),
                            security_advisory = new { severity = "high" } })),
                Repository + "/dependabot/alerts" => Json(new[]
                {
                    new { number = 4, state = "open", created_at = DateTimeOffset.UtcNow.AddDays(scenario == "old" ? -20 : -1),
                        security_advisory = new { severity = "high", description = "example-alert-payload" } }
                }),
                Repository + "/code-scanning/analyses" when scenario is "irrelevant" or "irrelevantOnFailure" or "ambiguous" =>
                    Json(new object[] { Analysis(7, -1, scenario == "irrelevantOnFailure" ? "failed" : ""),
                        new { id = scenario == "irrelevant" ? (int?)null : 8, @ref = Branch,
                            tool = new { name = scenario == "ambiguous" ? "CodeQL" : "OtherScanner" } } }),
                Repository + "/code-scanning/analyses" when scenario == "tieLowerIdFailed" =>
                    Json(new[] { Analysis(6, -1, "failed"), Analysis(7, -1, "") }),
                Repository + "/code-scanning/analyses" when scenario == "olderTie" =>
                    Json(new[] { Analysis(8, -1, ""), Analysis(7, -2, "failed"), Analysis(6, -2, "") }),
                Repository + "/code-scanning/analyses" when scenario == "tie" =>
                    Json(new[] { Analysis(6, -1, ""), Analysis(7, -1, "failed") }),
                Repository + "/code-scanning/analyses" => scenario == "failed"
                    ? Json(new[] { Analysis(7, -1, "example-analysis-error"), Analysis(6, -2, "") })
                    : Json(new[] { Analysis(7, scenario == "old" ? -20 : -1, "") }),
                _ => throw new InvalidOperationException(uri.AbsolutePath)
            };
            if (continuation is not null && uri.Query.StartsWith("?per_page=", StringComparison.Ordinal))
            {
                var page = Reads.Count(u => u.AbsolutePath == uri.AbsolutePath);
                var next = page == 1 ? continuation : page == 2 ? following : null;
                if (next is not null)
                    response.Headers.TryAddWithoutValidation("Link", $"<https://api.github.com{uri.AbsolutePath}?per_page=100&{next}>; rel=\"next\"");
            }
            return Task.FromResult(response);
        }

        private HttpResponseMessage MembershipPage()
        {
            var response = Json(new { total_count = scenario == "membershipExcluded" ? 1 : 2,
                repositories = new[] { new { id = 85 } } });
            if (scenario == "membershipIncluded")
                response.Headers.TryAddWithoutValidation("Link", $"<https://api.github.com{Organization}/actions/permissions/repositories?per_page=100&page=2>; rel=\"next\"");
            return response;
        }

        private object Analysis(int id, int days, string error) => new
        {
            id, @ref = scenario == "wrongTarget" ? "refs/heads/unrelated" : Branch,
            category = "/language:csharp", tool = new { name = "CodeQL" },
            created_at = collected.AddDays(days), commit_sha = new string('a', 40), error,
            warning = scenario == "warning" ? "private-warning" : scenario == "unknownWarning" ? null : ""
        };

        private HttpResponseMessage Keys(Uri address)
        {
            if (address.Query.Contains("&page=2", StringComparison.Ordinal))
            {
                if (scenario == "rateLimitedAfterViolation")
                {
                    var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new(TimeSpan.FromMinutes(2));
                    return limited;
                }
                return scenario == "paged"
                    ? Json(new[] { new { id = 41, read_only = false, key = "example-key-data" } })
                    : new(HttpStatusCode.Forbidden);
            }
            var valid = Json(new[] { new { id = scenario is "partialViolation" or "rateLimitedAfterViolation" ? 41 : 40,
                read_only = false, key = "example-key-data" } });
            if (scenario is "paged" or "partial" or "partialViolation" or "rateLimitedAfterViolation")
                valid.Headers.TryAddWithoutValidation("Link", $"<https://api.github.com{Repository}/keys?per_page=100&page=2>; rel=\"next\"");
            return valid;
        }

        private static HttpResponseMessage Selection(string pattern) => Json(new
        {
            github_owned_allowed = true, verified_allowed = false, patterns_allowed = new[] { pattern }
        });

        private HttpResponseMessage Fork(bool local) => Json(new
        {
            run_workflows_from_fork_pull_requests = local || scenario != "forkDisabled",
            send_secrets_and_variables = true, send_write_tokens_to_workflows = local,
            require_approval_for_fork_pr_workflows = scenario != "weak"
        });

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body))
        };
    }
}
