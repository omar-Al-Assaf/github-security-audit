using System.Net;
using System.Text.Json;
using Vanta.GitHub;

namespace Vanta.GitHub.Tests;

public sealed class CatalogBranchChecksTests
{
    private const string Root = "/repos/test-org/test-repo";
    private const string Branch = "refs/heads/main";
    private const string ReviewSettings = """{"dismiss_stale_reviews_on_push":true,"require_last_push_approval":false}""";
    private const string GoodContext = """{"required_status_checks":[{"context":"build","integration_id":55}]}""";
    private const string OtherContext = """{"required_status_checks":[{"context":"scan","integration_id":56}]}""";

    [Theory]
    [InlineData("SC-04", "classic", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-04", "partial", ApprovalCheckVerdict.Satisfied, false)]
    [InlineData("SC-04", "absent", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-05", "layered", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-05", "absent", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-05", "partial", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-06", "correct", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-06", "wrong", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-06", "any", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-06", "unrelated", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-06", "unknown", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-06", "conflict", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-07", "review", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-08", "review", ApprovalCheckVerdict.Violated, true)]
    [InlineData("SC-05", "changes", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-06", "changes", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-07", "changes", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-08", "changes", ApprovalCheckVerdict.Inconclusive, false)]
    [InlineData("SC-05", "changesOther", ApprovalCheckVerdict.Satisfied, false)]
    [InlineData("SC-07", "changesOther", ApprovalCheckVerdict.Satisfied, false)]
    [InlineData("SC-08", "changesOther", ApprovalCheckVerdict.Satisfied, false)]
    [InlineData("SC-09", "classic", ApprovalCheckVerdict.Satisfied, true)]
    [InlineData("SC-09", "protectedMissing", ApprovalCheckVerdict.Inconclusive, false)]
    public async Task EvaluatesThePinnedBranchAndDistinguishesUnavailableSettings(string check, string scenario,
        ApprovalCheckVerdict verdict, bool complete)
    {
        using var settings = JsonDocument.Parse(check switch
        {
            "SC-05" => """{"contexts":["build","scan"]}""",
            "SC-06" => """{"checks":[{"context":"build","appId":55}]}""",
            _ => """{"enabled":true}"""
        });
        using var handler = new GitHubFixture(check, scenario);
        using var http = new HttpClient(handler);
        var target = new GitHubRepositoryTarget("test-org", "test-repo", 45, 54);
        var result = Assert.IsType<RepositoryReadResult.CatalogRun>(await new GitHubRepositoryReader(http)
            .RunCatalogBranchCheckAsync(target, Branch, check, settings.RootElement, new GitHubReadSession("fixture"), default));
        Assert.Equal(new GitHubBranchScope(45, 54, Branch), result.Scope);
        Assert.Equal(check, result.CheckId);
        Assert.Equal(verdict, result.Verdict);
        Assert.Equal(complete, result.Complete);
        Assert.Contains(result.Evidence, read => read.Source == "Rulesets");
        Assert.Contains(result.Evidence, read => read.Source == "ClassicProtection");
        var branchReads = result.Evidence.Where(read => read.Source == "Branch").ToArray();
        Assert.Equal(2, branchReads.Length);
        Assert.All(branchReads, read => Assert.EndsWith("/main", read.Reference));
        Assert.True(branchReads[0].CollectedAt <= branchReads[1].CollectedAt);
        if (scenario == "unrelated")
        {
            Assert.Contains(result.Evidence, read => read.Reference.EndsWith("/protection", StringComparison.Ordinal));
            Assert.Contains(result.Evidence, read => read.Reference.EndsWith("/required_status_checks", StringComparison.Ordinal));
        }
        if (scenario is "changes" or "changesOther")
        {
            Assert.Contains(result.Evidence, read => read.CoverageLimitation == "RulesetChangedDuringCollection");
            var affected = scenario == "changes" ? 7 : 8;
            var snapshots = result.Evidence.Where(read => read.Source == "Rulesets")
                .SelectMany(read => read.Fields.EnumerateArray())
                .Where(rule => rule.GetProperty("rulesetId").GetInt32() == affected)
                .Select(rule => rule.GetProperty("parameters")).ToArray();
            Assert.Equal(2, snapshots.Length);
            Assert.False(JsonElement.DeepEquals(snapshots[0], snapshots[1]));
        }
        if (scenario == "layered")
        {
            Assert.Contains(result.Evidence, read => read.Source == "RulesetDetails" && read.Fields.GetProperty("rulesetId").GetInt64() == 7);
            Assert.Contains(result.Evidence, read => read.Source == "RulesetDetails" && read.Fields.GetProperty("sourceType").GetString() == "Organization");
        }
    }

    private sealed class GitHubFixture(string check, string scenario) : HttpMessageHandler
    {
        private int inventoryReads;
        private bool HasClassic => scenario is "classic" or "protectedMissing" or "unrelated";
        private string Type => check switch
        {
            "SC-04" => "deletion",
            "SC-05" or "SC-06" => "required_status_checks",
            "SC-07" or "SC-08" => "pull_request",
            _ => "required_signatures"
        };
        private bool HasRule => scenario is "review" or "layered" or "correct" or "wrong" or "any" or "conflict" or "unknown" or "changes" or "changesOther"
            || check == "SC-04" && scenario == "partial";
        private bool HasTwo => scenario is "layered" or "conflict" or "changesOther";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("fixture", request.Headers.Authorization?.Parameter);
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            var response = path switch
            {
                Root => Json("""{"id":45,"owner":{"id":54},"default_branch":"main"}"""),
                Root + "/branches/main" => Json(HasClassic
                    ? """{"name":"main","protected":true,"protection":{"enabled":true}}"""
                    : """{"name":"main","protected":false,"protection":{"enabled":false}}"""),
                Root + "/rules/branches/main" => Json(!HasRule ? "[]" : "[" + Rule(7, local: true, ++inventoryReads > 1)
                    + (HasTwo ? "," + Rule(8, local: false, inventoryReads > 1) : "") + "]"),
                Root + "/branches/main/protection" when scenario == "partial" => new(HttpStatusCode.Forbidden),
                Root + "/branches/main/protection" when scenario == "unrelated" => Json("""{"required_status_checks":{}}"""),
                Root + "/branches/main/protection/required_status_checks" => Json("""{"checks":[{"context":"build","app_id":55}],"contexts":["build","docs"]}"""),
                Root + "/branches/main/protection" when HasClassic => Json("""{"allow_deletions":{"enabled":false}}"""),
                Root + "/branches/main/protection" => new(HttpStatusCode.NotFound),
                Root + "/branches/main/protection/required_signatures" when scenario == "classic" => Json("""{"enabled":true}"""),
                Root + "/branches/main/protection/required_signatures" => new(HttpStatusCode.NotFound),
                Root + "/rulesets/7" => Json(Details(7, local: true, Parameters(7))),
                Root + "/rulesets/8" => Json(Details(8, local: false, Parameters(8))),
                _ => throw new InvalidOperationException(path)
            };
            return Task.FromResult(response);
        }

        private string Parameters(int id, bool confirmation = false) => (scenario, id) switch
        {
            ("changes" or "changesOther", _) when check == "SC-05" => Changed(id, confirmation) ? OtherContext
                : """{"required_status_checks":[{"context":"build","integration_id":55},{"context":"scan","integration_id":56}]}""",
            ("changes" or "changesOther", _) when check is "SC-07" or "SC-08" => Changed(id, confirmation)
                ? """{"dismiss_stale_reviews_on_push":false,"require_last_push_approval":false}"""
                : """{"dismiss_stale_reviews_on_push":true,"require_last_push_approval":true}""",
            ("changes", _) when confirmation => GoodContext.Replace("55", "99", StringComparison.Ordinal),
            ("conflict", 8) or ("wrong", 7) => GoodContext.Replace("55", "99", StringComparison.Ordinal),
            (_, 8) => OtherContext,
            ("review", _) => ReviewSettings,
            ("any", _) => GoodContext.Replace("55", "-1", StringComparison.Ordinal),
            ("unknown", _) => """{"required_status_checks":[{"context":"build"}]}""",
            _ => GoodContext
        };

        private bool Changed(int id, bool confirmation) => confirmation && (scenario == "changes" || id == 8);

        private string Rule(int id, bool local, bool confirmation = false) =>
            $$"""{"type":"{{Type}}","ruleset_id":{{id}},"ruleset_source_type":"{{(local ? "Repository" : "Organization")}}","ruleset_source":"{{(local ? "test-org/test-repo" : "test-org")}}","parameters":{{Parameters(id, confirmation)}}}""";

        private string Details(int id, bool local, string parameters) =>
            $$"""{"id":{{id}},"source_type":"{{(local ? "Repository" : "Organization")}}","source":"{{(local ? "test-org/test-repo" : "test-org")}}","target":"branch","enforcement":"active","rules":[{"type":"{{Type}}","parameters":{{parameters}}}]}""";

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
