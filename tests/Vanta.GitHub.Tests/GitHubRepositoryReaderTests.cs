using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Vanta.GitHub;

namespace Vanta.GitHub.Tests;

public sealed class GitHubRepositoryReaderTests
{
    private const string InstallationToken = "test-installation-token";
    private const string RepositoryUrl = "https://api.github.com/repos/example-org/example-repo";
    private const string RulesUrl = RepositoryUrl + "/rules/branches/main?per_page=100";
    private const string ClassicProtectionUrl = RepositoryUrl + "/branches/main/protection";
    private const string VerifiedPayload = """
        { "id": 9000000123, "owner": { "id": 7000000042 }, "default_branch": "main" }
        """;

    private static readonly GitHubRepositoryTarget Target =
        new("example-org", "example-repo", 9000000123, 7000000042);
    private static readonly GitHubBranchScope MainScope = new(Target.RepositoryId, Target.OwnerId, "refs/heads/main");

    [Fact]
    public async Task ReturnsDefaultBranchWhenBothIdentitiesMatch()
    {
        using var httpClient = new HttpClient(new StubGitHub(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(RepositoryUrl, request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(InstallationToken, request.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(VerifiedPayload) };
        }));

        var result = await new GitHubRepositoryReader(httpClient).ReadAsync(Target, InstallationToken);

        var verified = Assert.IsType<RepositoryReadResult.Verified>(result);
        Assert.Equal("main", verified.DefaultBranch);
    }

    [Theory]
    [InlineData(9000000124L, 7000000042L, RepositoryReadFailure.RepositoryIdMismatch)]
    [InlineData(9000000123L, 7000000043L, RepositoryReadFailure.OwnerIdMismatch)]
    public async Task RejectsAnInScopeAddressWhenItsIdentityDoesNotMatch(
        long repositoryId, long ownerId, RepositoryReadFailure expectedFailure)
    {
        var payload = $$"""
            { "id": {{repositoryId}}, "owner": { "id": {{ownerId}} }, "default_branch": "main" }
            """;
        using var httpClient = Respond(HttpStatusCode.OK, payload);

        var result = await new GitHubRepositoryReader(httpClient).ReadAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(expectedFailure), result);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ReportsHttpFailureWithoutClaimingTheRepositoryDoesNotExist(HttpStatusCode statusCode)
    {
        using var httpClient = Respond(statusCode, "{}");

        var result = await new GitHubRepositoryReader(httpClient).ReadAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, statusCode), result);
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("{ \"owner\": { \"id\": 7000000042 }, \"default_branch\": \"main\" }")]
    [InlineData("{ \"id\": 9000000123, \"default_branch\": \"main\" }")]
    [InlineData("{ \"id\": 9000000123, \"owner\": { \"id\": 7000000042 } }")]
    public async Task RejectsUnusableGitHubResponses(string payload)
    {
        using var httpClient = Respond(HttpStatusCode.OK, payload);

        var result = await new GitHubRepositoryReader(httpClient).ReadAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse), result);
    }

    [Fact]
    public async Task ReportsAConnectionFailureWithoutClaimingAnIdentity()
    {
        using var httpClient = new HttpClient(new StubGitHub(_ => throw new HttpRequestException()));

        var result = await new GitHubRepositoryReader(httpClient).ReadAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.TransportError), result);
    }

    [Fact]
    public async Task RejectsAResponseFromOutsideGitHubEvenWithMatchingIds()
    {
        using var httpClient = new HttpClient(new StubGitHub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://example.com/other"),
            Content = new StringContent(VerifiedPayload)
        }));

        var result = await new GitHubRepositoryReader(httpClient).ReadAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse), result);
    }

    [Theory]
    [InlineData(null, "main", "main")]
    [InlineData("refs/heads/release/stable", "release/stable", "release%2Fstable")]
    public async Task VerifiesTheSelectedBranchAndReturnsItsFullReference(
        string? pinnedReference, string branchName, string branchPath)
    {
        using var httpClient = RespondToBranch(
            branchPath, HttpStatusCode.OK, $$"""{ "name": "{{branchName}}" }""");

        var result = await new GitHubRepositoryReader(httpClient)
            .ReadBranchAsync(Target, InstallationToken, pinnedReference);

        Assert.Equal(new RepositoryReadResult.VerifiedBranch($"refs/heads/{branchName}"), result);
    }

    [Fact]
    public async Task DoesNotRequestABranchWhenRepositoryOwnershipCannotBeVerified()
    {
        using var httpClient = new HttpClient(new StubGitHub(request =>
        {
            Assert.Equal(RepositoryUrl, request.RequestUri?.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(VerifiedPayload.Replace("7000000042", "7000000043"))
            };
        }));

        var result = await new GitHubRepositoryReader(httpClient).ReadBranchAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.OwnerIdMismatch), result);
    }

    [Fact]
    public async Task DoesNotFallBackToTheDefaultWhenPinnedBranchCannotBeRead()
    {
        using var httpClient = RespondToBranch("previous", HttpStatusCode.NotFound, "{}");

        var result = await new GitHubRepositoryReader(httpClient)
            .ReadBranchAsync(Target, InstallationToken, "refs/heads/previous");

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, HttpStatusCode.NotFound), result);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{ \"name\": \"other\" }", false)]
    [InlineData("{ \"name\": \"main\" }", true)]
    public async Task RejectsResponsesThatDoNotProveTheRequestedBranch(string payload, bool redirected)
    {
        using var httpClient = RespondToBranch("main", HttpStatusCode.OK, payload, redirected);

        var result = await new GitHubRepositoryReader(httpClient).ReadBranchAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse), result);
    }

    [Theory]
    [InlineData(null, true, 1)]
    [InlineData("<?page=2>; rel=\"last NEXT\"", true, 2)]
    [InlineData("<?page=2>; rel=\"next\", <?page=3>; rel=\"next\"", false, 1)]
    [InlineData("<?page=2> rel=\"next\"", false, 1)]
    [InlineData("</user/installations/4/repositories?page=2>; rel=\"next\"", false, 1)]
    public async Task DirectoryRequiresUnambiguousPaginationEvenWithoutTotalCount(string? link, bool complete, int count)
    {
        using var client = new HttpClient(new StubGitHub(request =>
        {
            var route = request.RequestUri!.PathAndQuery;
            var response = route switch
            {
                "/user" => JsonResponse("""{"id":1,"login":"actor"}"""),
                "/user/installations?per_page=100" => JsonResponse("""{"installations":[{"id":3,"app_id":2,"account":{"id":4,"login":"org","type":"Organization"}}]}"""),
                "/orgs/org/memberships/actor" => JsonResponse("""{"role":"admin","state":"active","user":{"id":1}}"""),
                "/user/installations/3/repositories?per_page=100" => JsonResponse("""{"repositories":[{"id":5,"name":"one","owner":{"id":4}}]}"""),
                "/user/installations/3/repositories?page=2" => JsonResponse("""{"repositories":[{"id":6,"name":"two","owner":{"id":4}}]}"""),
                _ => throw new InvalidOperationException(route)
            };
            if (route == "/user/installations/3/repositories?per_page=100" && link is not null)
                response.Headers.TryAddWithoutValidation("Link", link);
            return response;
        }));
        var catalogs = await new GitHubDirectory(client).ReadOwnerInstallationsAsync("fixture", 1, 2, default);
        var catalog = Assert.Single(catalogs!);
        Assert.Equal(complete, catalog.Complete);
        Assert.Equal(count == 1 ? new long[] { 5 } : [5, 6], catalog.Repositories.Select(r => r.Id));
    }

    [Fact]
    public async Task ReturnsInheritedApprovalCountsWithTheirSourcesAcrossPages()
    {
        const string next = "https://api.github.com/repositories/9000000123/rules/branches/main?per_page=100&page=2";
        using var httpClient = RespondAfterBranchVerification(
            (RulesUrl, RulePage("Repository", "example-org/example-repo", 7, 0),
                $"<{next}>; rel=\"last NEXT\""),
            (next, RulePage("Organization", "example-org", 8, 2), $"<{RulesUrl}>; rel=\"prev\""));

        var result = await new GitHubRepositoryReader(httpClient).ReadBranchRulesAsync(Target, InstallationToken);

        var rules = Assert.IsType<RepositoryReadResult.BranchRules>(result);
        Assert.Equal(MainScope, rules.Scope);
        Assert.Null(rules.CoverageFailure);
        Assert.Equal([
            new AppliedBranchRule("pull_request", 7, "Repository", "example-org/example-repo", 0),
            new AppliedBranchRule("pull_request", 8, "Organization", "example-org", 2)
        ], rules.Rules);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "[]", true)]
    [InlineData(HttpStatusCode.Forbidden, "{}", false)]
    public async Task DistinguishesAnEmptyRulesListFromAnUnreadableOne(
        HttpStatusCode statusCode, string payload, bool complete)
    {
        using var httpClient = RespondAfterBranchVerification((RulesUrl, JsonResponse(payload, statusCode), null));

        var result = await new GitHubRepositoryReader(httpClient).ReadBranchRulesAsync(Target, InstallationToken);

        var rules = Assert.IsType<RepositoryReadResult.BranchRules>(result);
        Assert.Empty(rules.Rules);
        Assert.Equal(complete ? null : new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, statusCode),
            rules.CoverageFailure);
    }

    [Fact]
    public async Task RetainsObservedValuesWhenARequiredCountIsMissing()
    {
        const string payload = """
            [
              { "type": "pull_request", "ruleset_id": 1, "ruleset_source_type": "Repository",
                "ruleset_source": "example-org/example-repo", "parameters": {} },
              { "type": "pull_request", "ruleset_id": 2, "ruleset_source_type": "Organization",
                "ruleset_source": "example-org", "parameters": { "required_approving_review_count": 3 } },
              { "type": "non_fast_forward", "ruleset_id": 2, "ruleset_source_type": "Organization",
                "ruleset_source": "example-org" }
            ]
            """;
        using var httpClient = RespondAfterBranchVerification((RulesUrl, JsonResponse(payload), null));

        var result = await new GitHubRepositoryReader(httpClient).ReadBranchRulesAsync(Target, InstallationToken);

        var rules = Assert.IsType<RepositoryReadResult.BranchRules>(result);
        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse), rules.CoverageFailure);
        Assert.Equal([
            new AppliedBranchRule("pull_request", 1, "Repository", "example-org/example-repo", null),
            new AppliedBranchRule("pull_request", 2, "Organization", "example-org", 3),
            new AppliedBranchRule("non_fast_forward", 2, "Organization", "example-org", null)
        ], rules.Rules);
    }

    [Fact]
    public async Task RetainsTheFirstPageWhenALaterPageFails()
    {
        const string next = RulesUrl + "&page=2";
        using var httpClient = RespondAfterBranchVerification(
            (RulesUrl, RulePage("Organization", "example-org", 8, 2), $"<{next}>; rel=\"next\""),
            (next, JsonResponse("{}", HttpStatusCode.ServiceUnavailable), null));

        var result = await new GitHubRepositoryReader(httpClient).ReadBranchRulesAsync(Target, InstallationToken);

        var rules = Assert.IsType<RepositoryReadResult.BranchRules>(result);
        Assert.Equal(2, Assert.Single(rules.Rules).RequiredApprovingReviewCount);
        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, HttpStatusCode.ServiceUnavailable),
            rules.CoverageFailure);
    }

    [Theory]
    [InlineData("https://example.net/rules?page=2")]
    [InlineData("https://api.github.com/repos/example-org/another/rules/branches/main?page=2")]
    [InlineData(RepositoryUrl + "/rules/branches/main?page=2")]
    [InlineData(RulesUrl + "&page=3")]
    [InlineData(RulesUrl + "&page=2&page=3")]
    [InlineData(RulesUrl + "&page=2&per_page=50")]
    [InlineData(RulesUrl + "&page=2&filter=other")]
    [InlineData(RulesUrl)]
    [InlineData("?page=2")]
    public async Task MarksCoverageIncompleteWithoutFollowingAnUnsafeOrRepeatedNextLink(string next)
    {
        using var httpClient = RespondAfterBranchVerification((RulesUrl, JsonResponse("[]"), $"<{next}>; rel=\"next\""));

        var result = await new GitHubRepositoryReader(httpClient).ReadBranchRulesAsync(Target, InstallationToken);

        var rules = Assert.IsType<RepositoryReadResult.BranchRules>(result);
        Assert.Empty(rules.Rules);
        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse), rules.CoverageFailure);
    }

    [Fact]
    public async Task DoesNotFollowAmbiguousRulePagination()
    {
        const string next = RulesUrl + "&page=2";
        using var client = RespondAfterBranchVerification((RulesUrl, RulePage("Organization", "example-org", 8, 2),
            $"<{next}>; rel=\"last next\", <{next}>; rel=\"next\""));
        var result = await new GitHubRepositoryReader(client).ReadBranchRulesAsync(Target, InstallationToken);
        var rules = Assert.IsType<RepositoryReadResult.BranchRules>(result);
        Assert.Equal(8, Assert.Single(rules.Rules).RulesetId);
        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse), rules.CoverageFailure);
    }

    [Fact]
    public async Task DoesNotReadRulesWhenTheBranchCannotBeVerified()
    {
        using var httpClient = RespondToBranch("main", HttpStatusCode.NotFound, "{}");

        var result = await new GitHubRepositoryReader(httpClient).ReadBranchRulesAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, HttpStatusCode.NotFound), result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ReadsTheExplicitApprovalCountFromClassicProtection(int count)
    {
        var payload = $$"""{ "required_pull_request_reviews": { "required_approving_review_count": {{count}} } }""";
        using var httpClient = RespondAfterBranchVerification((ClassicProtectionUrl, JsonResponse(payload), null));

        var result = await new GitHubRepositoryReader(httpClient).ReadClassicProtectionAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.ClassicProtection(MainScope, count, null), result);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{ \"required_pull_request_reviews\": {} }")]
    [InlineData("{ \"required_pull_request_reviews\": { \"required_approving_review_count\": \"0\" } }")]
    public async Task LeavesTheClassicCountUnknownWhenItsValueCannotBeRead(string payload)
    {
        using var httpClient = RespondAfterBranchVerification((ClassicProtectionUrl, JsonResponse(payload), null));

        var result = await new GitHubRepositoryReader(httpClient).ReadClassicProtectionAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.ClassicProtection(MainScope, null,
            new RepositoryReadResult.Rejected(RepositoryReadFailure.InvalidResponse)), result);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ReportsAnUnreadableClassicProtectionLayerWithoutTreatingItAsAbsent(HttpStatusCode code)
    {
        using var httpClient = RespondAfterBranchVerification((ClassicProtectionUrl, JsonResponse("{}", code), null));

        var result = await new GitHubRepositoryReader(httpClient).ReadClassicProtectionAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.ClassicProtection(MainScope, null,
            new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, code)), result);
    }

    [Fact]
    public async Task DoesNotReadClassicProtectionWhenTheBranchCannotBeVerified()
    {
        using var httpClient = RespondToBranch("main", HttpStatusCode.NotFound, "{}");

        var result = await new GitHubRepositoryReader(httpClient).ReadClassicProtectionAsync(Target, InstallationToken);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, HttpStatusCode.NotFound), result);
    }

    [Fact]
    public async Task CollectsBothSourcesAndDecidesTheCheckOnThePinnedBranchAfterTheDefaultChanges()
    {
        using var httpClient = RespondAfterBranchVerification(VerifiedPayload.Replace("\"main\"", "\"future-default\""),
            (RulesUrl, RulePage("Organization", "example-org", 8, 1), null),
            (ClassicProtectionUrl, JsonResponse("""{ "required_pull_request_reviews": { "required_approving_review_count": 3 } }"""), null));

        var result = await new GitHubRepositoryReader(httpClient)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 3);

        var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(result);
        Assert.Equal(new ApprovalCheckResult(MainScope, ApprovalCheckVerdict.Satisfied, 3, 3, true, true), run.Judgment);
        Assert.Equal(new AppliedBranchRule("pull_request", 8, "Organization", "example-org", 1), Assert.Single(run.Rulesets.Rules));
        Assert.Equal(new RepositoryReadResult.ClassicProtection(MainScope, 3, null), run.ClassicEvidence);
    }

    [Theory]
    [InlineData(1, ApprovalCheckVerdict.Inconclusive)]
    [InlineData(2, ApprovalCheckVerdict.Satisfied)]
    public async Task KeepsTheReadEvidenceAndTheReasonWhenTheSecondProviderReadFails(int count, ApprovalCheckVerdict verdict)
    {
        using var httpClient = RespondAfterBranchVerification(
            (RulesUrl, RulePage("Organization", "example-org", 8, count), null),
            (ClassicProtectionUrl, JsonResponse("{}", HttpStatusCode.Forbidden), null));

        var result = await new GitHubRepositoryReader(httpClient)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 2);

        var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(result);
        Assert.Equal(new ApprovalCheckResult(MainScope, verdict, 2, count, true, false), run.Judgment);
        Assert.Equal(count, Assert.Single(run.Rulesets.Rules).RequiredApprovingReviewCount);
        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, HttpStatusCode.Forbidden),
            run.ClassicEvidence.CoverageFailure);
    }

    [Fact]
    public async Task StopsTheRunBeforeCollectingEvidenceWhenThePinnedBranchCannotBeVerified()
    {
        using var httpClient = RespondToBranch("previous", HttpStatusCode.NotFound, "{}");

        var result = await new GitHubRepositoryReader(httpClient)
            .RunApprovalCheckAsync(Target, InstallationToken, "refs/heads/previous", requiredApprovals: 2);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, HttpStatusCode.NotFound), result);
    }

    [Fact]
    public async Task RequiresTheCallerToPinABranchBeforeRunningTheCheck()
    {
        using var httpClient = new HttpClient(new StubGitHub(_ => throw new InvalidOperationException("Unexpected HTTP request.")));

        await Assert.ThrowsAsync<ArgumentNullException>(() => new GitHubRepositoryReader(httpClient)
            .RunApprovalCheckAsync(Target, InstallationToken, null!, requiredApprovals: 2));
    }

    [Theory]
    [InlineData(true, ApprovalCheckVerdict.Violated)]
    [InlineData(false, ApprovalCheckVerdict.Inconclusive)]
    public async Task UsesTheRepeatedRulesetReadingOnlyWhenTheApprovalCountSettles(
        bool settles, ApprovalCheckVerdict expected)
    {
        using var http = RespondAfterBranchVerification(
            (RulesUrl, ApprovalRules((7, 1), (7, 3), (8, 1)), null),
            (RulesUrl, settles ? ApprovalRules((7, 1), (8, 1)) : ApprovalRules((7, 1), (7, 3), (8, 1)), null),
            (ClassicProtectionUrl, JsonResponse("""{ "required_pull_request_reviews": { "required_approving_review_count": 1 } }"""), null));

        var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(await new GitHubRepositoryReader(http)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 2));

        Assert.Equal(expected, run.Judgment.Verdict);
        Assert.Equal(1, run.Judgment.HighestProvenApprovals);
        Assert.Equal(settles, run.Judgment.RulesetsComplete);
        if (!settles)
        {
            Assert.Equal(8L, Assert.Single(run.Rulesets.Rules).RulesetId);
            Assert.Equal(RepositoryReadFailure.ConflictingEvidence, run.Rulesets.CoverageFailure?.Reason);
        }
    }

    [Fact]
    public async Task RetainsIndependentRulesetEvidenceIfTheConflictRetryIsIncomplete()
    {
        using var http = RespondAfterBranchVerification(
            (RulesUrl, ApprovalRules((7, 1), (7, 3), (8, 2)), null),
            (RulesUrl, JsonResponse("{}", HttpStatusCode.ServiceUnavailable), null),
            (ClassicProtectionUrl, JsonResponse("{}", HttpStatusCode.Forbidden), null));

        var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(await new GitHubRepositoryReader(http)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 2));

        Assert.Equal(ApprovalCheckVerdict.Satisfied, run.Judgment.Verdict);
        Assert.False(run.Judgment.RulesetsComplete);
        Assert.Equal(8L, Assert.Single(run.Rulesets.Rules).RulesetId);
    }

    [Fact]
    public async Task PartialRetryExcludesConflictsWithinAndBetweenReadingsButKeepsIndependentRules()
    {
        const string next = RulesUrl + "&page=2";
        using var http = RespondAfterBranchVerification(
            (RulesUrl, ApprovalRules((7, 1), (7, 4), (8, 4), (9, 1), (10, 1)), null),
            (RulesUrl, ApprovalRules((7, 4), (8, 1), (9, 1), (11, 2)), $"<{next}>; rel=\"next\""),
            (next, JsonResponse("{}", HttpStatusCode.ServiceUnavailable), null),
            (ClassicProtectionUrl, JsonResponse("{}", HttpStatusCode.Forbidden), null));

        var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(await new GitHubRepositoryReader(http)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 3));

        Assert.Equal(ApprovalCheckVerdict.Inconclusive, run.Judgment.Verdict);
        Assert.Equal(2, run.Judgment.HighestProvenApprovals);
        Assert.False(run.Judgment.RulesetsComplete);
        Assert.Equal([9L, 10L, 11L], run.Rulesets.Rules.Select(rule => rule.RulesetId).Order());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, run.RetryableCoverageFailure?.StatusCode);
        Assert.Equal(3, run.RulesetReads.Count);
    }

    [Fact]
    public async Task DiscardsTheAssessmentWhenRepositoryIdentityCannotBeReconfirmed()
    {
        using var http = RespondWithinVerifiedScope(VerifiedPayload, VerifiedPayload.Replace("9000000123", "9000000124"),
            (RulesUrl, ApprovalRules((7, 4)), null),
            (ClassicProtectionUrl, JsonResponse("""{ "required_pull_request_reviews": { "required_approving_review_count": 1 } }"""), null));

        var result = await new GitHubRepositoryReader(http)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 2);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.RepositoryIdMismatch), result);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ReturnsGitHubRetryTimeWithoutSendingMoreEvidenceRequests(HttpStatusCode status)
    {
        var retryAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds());
        var limited = JsonResponse("{}", status);
        if (status == HttpStatusCode.Forbidden)
        {
            limited.Headers.Add("X-RateLimit-Remaining", "0");
            limited.Headers.Add("X-RateLimit-Reset", retryAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(retryAt);
        }

        using var http = RespondAfterBranchVerification((RulesUrl, limited, null));
        var result = await new GitHubRepositoryReader(http)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 2);

        Assert.Equal(new RepositoryReadResult.Rejected(RepositoryReadFailure.RateLimited, status, retryAt), result);
    }

    [Fact]
    public async Task UsesTheFallbackWaitForAReportedSecondaryRateLimitWithoutHeaders()
    {
        var before = DateTimeOffset.UtcNow;
        using var http = RespondAfterBranchVerification((RulesUrl,
            JsonResponse("""{ "message": "You have exceeded a secondary rate limit." }""", HttpStatusCode.Forbidden), null));

        var result = Assert.IsType<RepositoryReadResult.Rejected>(await new GitHubRepositoryReader(http)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 2));

        Assert.Equal(RepositoryReadFailure.RateLimited, result.Reason);
        Assert.InRange(result.RetryNotBefore!.Value, before.AddMinutes(1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    private static HttpResponseMessage ApprovalRules(params (int Id, int Count)[] rules) => JsonResponse(
        JsonSerializer.Serialize(rules.Select(rule => new
        {
            type = "pull_request",
            ruleset_id = rule.Id,
            ruleset_source_type = "Repository",
            ruleset_source = "example-org/example-repo",
            parameters = new { required_approving_review_count = rule.Count }
        })));

    [Theory]
    [InlineData("{\"required_pull_request_reviews\":null}", HttpStatusCode.OK, null, ApprovalCheckVerdict.Violated)]
    [InlineData("{\"required_pull_request_reviews\":{}}", HttpStatusCode.OK, null, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{}", HttpStatusCode.NotFound, null, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{}", HttpStatusCode.NotFound, true, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{}", HttpStatusCode.NotFound, false, ApprovalCheckVerdict.Violated)]
    [InlineData("{}", HttpStatusCode.Forbidden, false, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{\"required_pull_request_reviews\":{\"required_approving_review_count\":0}}",
        HttpStatusCode.OK, true, ApprovalCheckVerdict.Satisfied)]
    public async Task PullRequestRequirementDistinguishesConfirmedAbsenceFromUnreadableProtection(
        string classic, HttpStatusCode status, bool? isProtected, ApprovalCheckVerdict expected)
    {
        using var http = RespondWithinVerifiedScope(VerifiedPayload, VerifiedPayload,
            System.Text.Json.JsonSerializer.Serialize(new { name = "main", @protected = isProtected }),
            (RulesUrl, JsonResponse("[]"), null), (ClassicProtectionUrl, JsonResponse(classic, status), null));

        var result = await new GitHubRepositoryReader(http).RunBranchRestrictionAsync(Target,
            new GitHubReadSession(InstallationToken), MainScope.Reference, BranchRestriction.PullRequest);

        var run = Assert.IsType<RepositoryReadResult.BranchRestrictionRun>(result);
        Assert.Equal(expected, run.Judgment.Verdict);
        Assert.Equal(expected == ApprovalCheckVerdict.Inconclusive ? null : (bool?)(expected == ApprovalCheckVerdict.Satisfied),
            run.Judgment.Configured);
        var source = Assert.Single(run.Evidence, read => read.Source == "ClassicProtection");
        Assert.Equal(expected == ApprovalCheckVerdict.Inconclusive, source.CoverageLimitation is not null);
        if (status == HttpStatusCode.NotFound && isProtected == false)
            Assert.Equal(2, run.Evidence.Count(read => read.Source == "Branch"));
    }

    [Theory]
    [InlineData("", "Organization", "BypassActorsUnavailable", null)]
    [InlineData(",\"bypass_actors\":[]", "Organization", null, 0)]
    [InlineData(",\"bypass_actors\":[{\"actor_type\":\"Team\",\"actor_id\":42,\"bypass_mode\":\"always\"}]",
        "Organization", null, 1)]
    [InlineData(",\"bypass_actors\":[{\"actor_type\":\"Team\",\"bypass_mode\":\"always\"}]",
        "Organization", "BypassActorsUnavailable", null)]
    [InlineData(",\"bypass_actors\":[]", "Repository", "RulesetDetailDoesNotMatch", null)]
    public async Task BypassEvidenceUsesTheMatchedRulesetWithoutChangingTheConfiguredRequirement(
        string actorsField, string sourceType, string? limitation, int? visibleActors)
    {
        const string rule = """
            [{"type":"pull_request","ruleset_id":8,"ruleset_source_type":"Organization","ruleset_source":"example-org"}]
            """;
        var detail = $$"""
            {"id":8,"source_type":"{{sourceType}}","source":"example-org","target":"branch",
             "enforcement":"active","rules":[{"type":"pull_request"}]{{actorsField}}}
            """;
        using var http = RespondAfterBranchVerification((RulesUrl, JsonResponse(rule), null),
            (ClassicProtectionUrl, JsonResponse("{}", HttpStatusCode.Forbidden), null),
            (RepositoryUrl + "/rulesets/8?includes_parents=true", JsonResponse(detail), null),
            (RulesUrl, JsonResponse(rule), null));

        var result = await new GitHubRepositoryReader(http).RunBranchRestrictionAsync(Target,
            new GitHubReadSession(InstallationToken), MainScope.Reference, BranchRestriction.PullRequest);

        var run = Assert.IsType<RepositoryReadResult.BranchRestrictionRun>(result);
        Assert.Equal(ApprovalCheckVerdict.Satisfied, run.Judgment.Verdict);
        Assert.False(run.Judgment.ClassicProtectionComplete);
        var bypass = Assert.Single(run.Evidence, read => read.Source == "RulesetBypass");
        Assert.Equal(limitation, bypass.Limitation);
        var actors = bypass.Fields.GetProperty("bypassActors");
        if (visibleActors is int count)
            Assert.Equal(count, actors.GetArrayLength());
        else
            Assert.Equal(System.Text.Json.JsonValueKind.Null, actors.ValueKind);
    }

    [Theory]
    [InlineData("{}", ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{\"required_pull_request_reviews\":{\"required_approving_review_count\":0}}", ApprovalCheckVerdict.Satisfied)]
    public async Task AnUnstableRulesetCannotProveTheRequirementButAnIndependentClassicRuleCan(
        string classic, ApprovalCheckVerdict expected)
    {
        using var http = RespondAfterBranchVerification((RulesUrl, RulePage("Organization", "example-org", 8, 0), null),
            (ClassicProtectionUrl, JsonResponse(classic), null),
            (RepositoryUrl + "/rulesets/8?includes_parents=true",
                JsonResponse("""
                    {"id":8,"source_type":"Organization","source":"example-org","target":"branch",
                     "enforcement":"active","rules":[{"type":"pull_request"}],"bypass_actors":[]}
                    """), null),
            (RulesUrl, JsonResponse("[]"), null));

        var result = await new GitHubRepositoryReader(http).RunBranchRestrictionAsync(Target,
            new GitHubReadSession(InstallationToken), MainScope.Reference, BranchRestriction.PullRequest);

        var run = Assert.IsType<RepositoryReadResult.BranchRestrictionRun>(result);
        Assert.Equal(expected, run.Judgment.Verdict);
        Assert.False(run.Judgment.RulesetsComplete);
        Assert.Contains(run.Evidence, read => read.CoverageLimitation == "RulesetNotConfirmedAfterRead");
        Assert.All(run.Evidence.Where(read => read.Source == "Rulesets"),
            read => Assert.Empty(read.Fields.GetProperty("pullRequestRules").EnumerateArray()));
    }

    [Theory]
    [InlineData("{\"allow_force_pushes\":{\"enabled\":false}}", HttpStatusCode.OK, HttpStatusCode.OK, null, false, ApprovalCheckVerdict.Satisfied)]
    [InlineData("{\"allow_force_pushes\":{\"enabled\":true}}", HttpStatusCode.OK, HttpStatusCode.OK, null, true, ApprovalCheckVerdict.Violated)]
    [InlineData("{\"allow_force_pushes\":{\"enabled\":true}}", HttpStatusCode.OK, HttpStatusCode.Forbidden, null, true, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{\"allow_force_pushes\":{\"enabled\":false}}", HttpStatusCode.OK, HttpStatusCode.Forbidden, null, false, ApprovalCheckVerdict.Satisfied)]
    [InlineData("{\"allow_force_pushes\":{\"enabled\":\"false\"}}", HttpStatusCode.OK, HttpStatusCode.OK, null, null, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{\"allow_force_pushes\":null}", HttpStatusCode.OK, HttpStatusCode.OK, null, null, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{}", HttpStatusCode.OK, HttpStatusCode.OK, true, null, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{}", HttpStatusCode.NotFound, HttpStatusCode.OK, true, null, ApprovalCheckVerdict.Inconclusive)]
    [InlineData("{}", HttpStatusCode.NotFound, HttpStatusCode.OK, false, null, ApprovalCheckVerdict.Violated)]
    [InlineData("{}", HttpStatusCode.Forbidden, HttpStatusCode.OK, false, null, ApprovalCheckVerdict.Inconclusive)]
    public async Task ForcePushRestrictionPreservesExplicitValuesAndRequiresEvidenceOfAbsence(
        string classic, HttpStatusCode classicStatus, HttpStatusCode rulesStatus, bool? branchProtected,
        bool? allowForcePushes, ApprovalCheckVerdict expected)
    {
        var branch = System.Text.Json.JsonSerializer.Serialize(new { name = "main", @protected = branchProtected });
        var rules = allowForcePushes == true && rulesStatus == HttpStatusCode.OK
            ? RulePage("Repository", "example-org/example-repo", 8, 2)
            : JsonResponse("[]", rulesStatus);
        using var http = RespondWithinVerifiedScope(VerifiedPayload, VerifiedPayload, branch,
            (RulesUrl, rules, null), (ClassicProtectionUrl, JsonResponse(classic, classicStatus), null));

        var result = await new GitHubRepositoryReader(http).RunBranchRestrictionAsync(Target,
            new GitHubReadSession(InstallationToken), MainScope.Reference, BranchRestriction.ForcePush);

        var run = Assert.IsType<RepositoryReadResult.BranchRestrictionRun>(result);
        Assert.Equal(BranchRestriction.ForcePush, run.Restriction);
        Assert.Equal(expected, run.Judgment.Verdict);
        Assert.Equal(expected == ApprovalCheckVerdict.Inconclusive ? null : (bool?)(expected == ApprovalCheckVerdict.Satisfied),
            run.Judgment.Configured);
        var classicRead = Assert.Single(run.Evidence, read => read.Source == "ClassicProtection");
        var raw = classicRead.Fields.GetProperty("allowForcePushesEnabled");
        if (allowForcePushes is bool allowed)
            Assert.Equal(allowed, raw.GetBoolean());
        else
            Assert.Equal(System.Text.Json.JsonValueKind.Null, raw.ValueKind);
        if (classicStatus == HttpStatusCode.NotFound && branchProtected == false)
            Assert.Equal(2, run.Evidence.Count(read => read.Source == "Branch"));
    }

    [Theory]
    [InlineData("non_fast_forward", "", "BypassActorsUnavailable", null)]
    [InlineData("non_fast_forward", ",\"bypass_actors\":[]", null, 0)]
    [InlineData("non_fast_forward", ",\"bypass_actors\":[{\"actor_type\":\"Team\",\"actor_id\":42,\"bypass_mode\":\"pull_request\"}]",
        null, 1)]
    [InlineData("pull_request", ",\"bypass_actors\":[]", "RulesetDetailDoesNotMatch", null)]
    public async Task AnActiveForcePushRuleBlocksEvenWhenClassicAllowsAndBypassCoverageVaries(
        string detailRule, string actorField, string? bypassLimitation, int? actorCount)
    {
        const string rules = """
            [{"type":"non_fast_forward","ruleset_id":9,"ruleset_source_type":"Organization","ruleset_source":"example-org"}]
            """;
        using var http = RespondAfterBranchVerification((RulesUrl, JsonResponse(rules), null),
            (ClassicProtectionUrl, JsonResponse("""{"allow_force_pushes":{"enabled":true}}"""), null),
            (RepositoryUrl + "/rulesets/9?includes_parents=true", JsonResponse($$"""
                {"id":9,"source_type":"Organization","source":"example-org","target":"branch","enforcement":"active",
                 "rules":[{"type":"{{detailRule}}"}]{{actorField}}}
                """), null),
            (RulesUrl, JsonResponse(rules), null));

        var result = await new GitHubRepositoryReader(http).RunBranchRestrictionAsync(Target,
            new GitHubReadSession(InstallationToken), MainScope.Reference, BranchRestriction.ForcePush);

        var run = Assert.IsType<RepositoryReadResult.BranchRestrictionRun>(result);
        Assert.Equal(ApprovalCheckVerdict.Satisfied, run.Judgment.Verdict);
        Assert.True(run.Judgment.Configured);
        Assert.True(Assert.Single(run.Evidence, read => read.Source == "ClassicProtection")
            .Fields.GetProperty("allowForcePushesEnabled").GetBoolean());
        var rule = Assert.Single(run.Evidence.First(read => read.Source == "Rulesets")
            .Fields.GetProperty("nonFastForwardRules").EnumerateArray());
        Assert.Equal(9, rule.GetProperty("rulesetId").GetInt64());
        var bypass = Assert.Single(run.Evidence, read => read.Source == "RulesetBypass");
        Assert.Equal(bypassLimitation, bypass.Limitation);
        var actors = bypass.Fields.GetProperty("bypassActors");
        if (actorCount is int count)
        {
            Assert.Equal(count, actors.GetArrayLength());
            if (count == 1)
                Assert.Equal("pull_request", actors[0].GetProperty("bypassMode").GetString());
        }
        else
            Assert.Equal(System.Text.Json.JsonValueKind.Null, actors.ValueKind);
    }

    [Theory]
    [InlineData("{\"required_pull_request_reviews\":null}", HttpStatusCode.OK, null, true)]
    [InlineData("{}", HttpStatusCode.OK, null, false)]
    [InlineData("{}", HttpStatusCode.NotFound, null, false)]
    [InlineData("{}", HttpStatusCode.NotFound, false, true)]
    public async Task ApprovalCheckUsesZeroOnlyForConfirmedClassicAbsence(
        string classic, HttpStatusCode status, bool? isProtected, bool confirmed)
    {
        var branch = System.Text.Json.JsonSerializer.Serialize(new { name = "main", @protected = isProtected });
        using var http = RespondWithinVerifiedScope(VerifiedPayload, VerifiedPayload, branch,
            (RulesUrl, JsonResponse("[]"), null), (ClassicProtectionUrl, JsonResponse(classic, status), null));

        var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(await new GitHubRepositoryReader(http)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 2));
        Assert.Equal(confirmed ? ApprovalCheckVerdict.Violated : ApprovalCheckVerdict.Inconclusive, run.Judgment.Verdict);
        Assert.Equal(confirmed ? 0 : (int?)null, run.Judgment.HighestProvenApprovals);
        Assert.Equal(confirmed, run.Judgment.ClassicProtectionComplete);
        if (confirmed && status == HttpStatusCode.NotFound)
            Assert.All(run.BranchReads, read => Assert.False(read.Protected));
    }

    [Theory]
    [InlineData("SC-01")]
    [InlineData("SC-02")]
    [InlineData("SC-03")]
    public async Task ChangingClassicProtectionInvalidatesItsEvidenceEvenWhenRulesKeepTheBranchProtected(string check)
    {
        var branchReads = 0;
        using var http = new HttpClient(new StubGitHub(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            RepositoryUrl => JsonResponse(VerifiedPayload),
            RepositoryUrl + "/branches/main" => JsonResponse(JsonSerializer.Serialize(
                new { name = "main", @protected = true, protection = new { enabled = ++branchReads == 1 } })),
            RepositoryUrl + "/rules/branches/main" => JsonResponse("""
                [{"type":"deletion","ruleset_id":7,"ruleset_source_type":"Repository","ruleset_source":"example-org/example-repo"}]
                """),
            ClassicProtectionUrl => JsonResponse("""
                {"required_pull_request_reviews":{"required_approving_review_count":2},"allow_force_pushes":{"enabled":false}}
                """),
            _ => throw new InvalidOperationException("Unexpected GitHub request.")
        }));
        var reader = new GitHubRepositoryReader(http);
        if (check == "SC-02")
        {
            var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(await reader.RunApprovalCheckAsync(
                Target, InstallationToken, MainScope.Reference, 2));
            Assert.Equal(ApprovalCheckVerdict.Inconclusive, run.Judgment.Verdict);
            Assert.False(run.Judgment.ClassicProtectionComplete);
            Assert.Null(run.Judgment.HighestProvenApprovals);
            Assert.Equal(2, run.BranchReads.Count);
            return;
        }
        var result = Assert.IsType<RepositoryReadResult.BranchRestrictionRun>(await reader.RunBranchRestrictionAsync(
            Target, new GitHubReadSession(InstallationToken), MainScope.Reference,
            check == "SC-01" ? BranchRestriction.PullRequest : BranchRestriction.ForcePush));
        Assert.Equal(ApprovalCheckVerdict.Inconclusive, result.Judgment.Verdict);
        Assert.False(result.Judgment.ClassicProtectionComplete);
        Assert.Equal(new[] { true, false }, result.Evidence.Where(r => r.Source == "Branch")
            .Select(r => r.Fields.GetProperty("classicProtectionEnabled").GetBoolean()));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 0, ApprovalCheckVerdict.Inconclusive)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2, ApprovalCheckVerdict.Satisfied)]
    [InlineData(HttpStatusCode.OK, 0, ApprovalCheckVerdict.Inconclusive)]
    public async Task ChangingProtectionDoesNotEraseTheClassicReadingOrItsRetryReason(
        HttpStatusCode status, int independentApprovals, ApprovalCheckVerdict expected)
    {
        var branchReads = 0;
        using var http = new HttpClient(new StubGitHub(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            RepositoryUrl => JsonResponse(VerifiedPayload),
            RepositoryUrl + "/branches/main" => JsonResponse(
                ++branchReads == 1 ? """{"name":"main","protected":true}""" : """{"name":"main","protected":false}"""),
            RepositoryUrl + "/rules/branches/main" => independentApprovals == 0
                ? JsonResponse("[]") : RulePage("Repository", "example-org/example-repo", 7, 2),
            ClassicProtectionUrl => JsonResponse("""{"required_pull_request_reviews":{"required_approving_review_count":3}}""", status),
            _ => throw new InvalidOperationException("Unexpected GitHub request.")
        }));
        var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(await new GitHubRepositoryReader(http)
            .RunApprovalCheckAsync(Target, InstallationToken, MainScope.Reference, requiredApprovals: 2));

        Assert.Equal(expected, run.Judgment.Verdict);
        Assert.Equal(RepositoryReadFailure.ConflictingEvidence, run.ClassicEvidence.CoverageFailure?.Reason);
        Assert.Equal(status, run.ClassicRead!.StatusCode);
        Assert.Equal(status == HttpStatusCode.OK ? 3 : (int?)null, run.ClassicRead.ObservedApprovalCount);
        Assert.Null(run.ClassicEvidence.RequiredApprovingReviewCount);
        Assert.Equal(status == HttpStatusCode.ServiceUnavailable && independentApprovals == 0
            ? HttpStatusCode.ServiceUnavailable : (HttpStatusCode?)null, run.RetryableCoverageFailure?.StatusCode);
    }

    private static HttpClient RespondAfterBranchVerification(
        params (string Url, HttpResponseMessage Response, string? Link)[] replies) =>
        RespondAfterBranchVerification(VerifiedPayload, replies);

    private static HttpClient RespondAfterBranchVerification(string repositoryPayload,
        params (string Url, HttpResponseMessage Response, string? Link)[] replies) =>
        RespondWithinVerifiedScope(repositoryPayload, repositoryPayload, replies);

    private static HttpClient RespondWithinVerifiedScope(string repositoryPayload, string recheckedRepositoryPayload,
        params (string Url, HttpResponseMessage Response, string? Link)[] replies) =>
        RespondWithinVerifiedScope(repositoryPayload, recheckedRepositoryPayload, """{ "name": "main" }""", replies);

    private static HttpClient RespondWithinVerifiedScope(string repositoryPayload, string recheckedRepositoryPayload,
        string branchPayload, params (string Url, HttpResponseMessage Response, string? Link)[] replies)
    {
        var orderedReplies = new Queue<(string Url, HttpResponseMessage Response, string? Link)>([
            (RepositoryUrl, JsonResponse(repositoryPayload), null),
            (RepositoryUrl + "/branches/main", JsonResponse(branchPayload), null),
            .. replies,
            (RepositoryUrl, JsonResponse(recheckedRepositoryPayload), null),
            (RepositoryUrl + "/branches/main", JsonResponse(branchPayload), null)
        ]);
        return new HttpClient(new StubGitHub(request =>
        {
            var (url, response, link) = orderedReplies.Dequeue();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(url, request.RequestUri?.AbsoluteUri);
            Assert.Equal(InstallationToken, request.Headers.Authorization?.Parameter);
            if (link is not null)
                Assert.True(response.Headers.TryAddWithoutValidation("Link", link));

            return response;
        }));
    }

    [Theory]
    [InlineData(10, 10, null)]
    [InlineData(10, 10, "DefaultBranchStatusUnverified", true)]
    [InlineData(2, 3, "PullRequestRequirementUnavailable")]
    [InlineData(11, 11, "PullRequestRequirementOutsideRepairModel")]
    [InlineData(0, 0, "PullRequestRequirementUnavailable", false, "sparse")]
    [InlineData(0, 0, "PullRequestRequirementUnavailable", false, "sparseDetail")]
    [InlineData(0, 0, "PullRequestRequirementUnavailable", false, "listedRestriction")]
    [InlineData(0, 0, "ChangedRulesetInventory", false, "changedRestriction")]
    [InlineData(0, 0, "PullRequestRequirementOutsideRepairModel", false, "restricted")]
    public async Task RepairReaderBindsNumericThresholdAndPullRequestTeamToConfirmedLayer(
        int listed, int detail, string? limitation, bool defaultChanged = false, string scenario = "simple")
    {
        int detailReads = 0;
        string Parameters(int count, bool inventory) =>
            scenario == "sparse" || scenario == "sparseDetail" && !inventory
                ? JsonSerializer.Serialize(new { required_approving_review_count = count })
                : JsonSerializer.Serialize(new
                {
                    required_approving_review_count = count, require_code_owner_review = false,
                    dismiss_stale_reviews_on_push = false, required_review_thread_resolution = false,
                    require_last_push_approval = scenario == "restricted" || inventory && (scenario == "listedRestriction"
                        || scenario == "changedRestriction" && detailReads > 0)
                });
        using var client = new HttpClient(new StubGitHub(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri!.AbsolutePath.EndsWith("/rulesets/7", StringComparison.Ordinal)) detailReads++;
            var defaultBranch = defaultChanged && detailReads >= 2 ? "another" : "main";
            return request.RequestUri.AbsolutePath switch
            {
                "/repos/example-org/example-repo" => JsonResponse($$"""{"id":9000000123,"owner":{"id":7000000042},"default_branch":"{{defaultBranch}}","archived":false,"disabled":false,"allow_merge_commit":true}"""),
                "/repos/example-org/example-repo/branches/main" => JsonResponse("""{"name":"main","protected":true,"protection":{"enabled":false}}"""),
                "/repos/example-org/example-repo/branches/main/protection" => new(HttpStatusCode.NotFound),
                "/repos/example-org/example-repo/rules/branches/main" => JsonResponse($$"""
                    [{"type":"pull_request","ruleset_id":7,"ruleset_source_type":"Repository",
                    "ruleset_source":"example-org/example-repo","parameters":{{Parameters(listed, true)}} }]
                    """),
                "/repos/example-org/example-repo/rulesets/7" => JsonResponse($$$"""
                    {"id":7,"source_type":"Repository","source":"example-org/example-repo","target":"branch","enforcement":"active",
                    "conditions":{"ref_name":{"include":["refs/heads/main"],"exclude":[]}},
                    "rules":[{"type":"pull_request","parameters":{{{Parameters(detail, false)}}}}],
                    "bypass_actors":[{"actor_type":"Team","actor_id":42,"bypass_mode":"pull_request"}]}
                    """),
                "/organizations/7000000042/team/42" => JsonResponse("""{"id":42,"organization":{"id":7000000042}}"""),
                "/organizations/7000000042/team/42/memberships/release" => JsonResponse("""{"state":"active"}"""),
                "/repos/example-org/example-repo/collaborators/release/permission" => JsonResponse("""{"role_name":"write","user":{"id":17,"login":"release"}}"""),
                _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath)
            };
        }));
        var model = await new GitHubRepositoryReader(client).ReadRepairModelAsync(Target, "refs/heads/main", [(17, "release")],
            true, new GitHubReadSession(InstallationToken), default, verifyDeletion: true);
        Assert.Equal(limitation, model.Limitation);
        var metadata = model.Reads.Where(read => read.Source == "RepositoryDefaultBranch").ToArray();
        Assert.All(metadata, read =>
        {
            Assert.Equal("/repos/example-org/example-repo", read.Reference);
            Assert.NotEqual(default, read.CollectedAt);
        });
        if (limitation is null || defaultChanged)
        {
            Assert.Equal(new[] { "main", defaultChanged ? "another" : "main" },
                metadata.Select(read => read.Fields.GetProperty("defaultBranch").GetString()));
        }
        if (limitation is not null)
        {
            Assert.Empty(model.Layers);
            Assert.Equal(limitation == "PullRequestRequirementOutsideRepairModel", model.Unsupported);
            return;
        }
        var layer = Assert.Single(model.Layers);
        Assert.True(model.IsDefaultBranch);
        Assert.Equal(detail, layer.ReviewCount);
        Assert.Empty(layer.BypassTeamMembers!);
        Assert.Equal(17L, Assert.Single(layer.PullRequestBypassTeams![42]));
        Assert.Equal(2, model.Reads.Count(read => read.Source == "RulesetDetails"));
    }

    private static HttpResponseMessage RulePage(string sourceType, string source, long id, int count) =>
        JsonResponse($$"""
            [{ "type": "pull_request", "ruleset_id": {{id}}, "ruleset_source_type": "{{sourceType}}",
               "ruleset_source": "{{source}}", "parameters": { "required_approving_review_count": {{count}} } }]
            """);

    private static HttpResponseMessage JsonResponse(string payload, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode) { Content = new StringContent(payload) };

    private static HttpClient RespondToBranch(
        string branchPath, HttpStatusCode statusCode, string payload, bool redirected = false)
    {
        var urls = new Queue<string>([RepositoryUrl, $"{RepositoryUrl}/branches/{branchPath}"]);
        return new HttpClient(new StubGitHub(request =>
        {
            var expectedUrl = urls.Dequeue();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(expectedUrl, request.RequestUri?.AbsoluteUri);
            Assert.Equal(InstallationToken, request.Headers.Authorization?.Parameter);

            if (expectedUrl == RepositoryUrl)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(VerifiedPayload) };

            var response = new HttpResponseMessage(statusCode) { Content = new StringContent(payload) };
            if (redirected)
                response.RequestMessage = new HttpRequestMessage(HttpMethod.Get,
                    $"https://api.github.com/repos/example-org/other-repo/branches/{branchPath}");

            return response;
        }));
    }

    private static HttpClient Respond(HttpStatusCode statusCode, string payload) =>
        new(new StubGitHub(_ => new HttpResponseMessage(statusCode) { Content = new StringContent(payload) }));

    private sealed class StubGitHub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }
}
