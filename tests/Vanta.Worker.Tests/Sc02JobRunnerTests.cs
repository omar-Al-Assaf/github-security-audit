using System.Net;
using Vanta.GitHub;

namespace Vanta.Worker.Tests;

public sealed class Sc02JobRunnerTests
{
    private const string InstallationToken = "test-installation-token";
    private const string RepositoryPath = "/repos/example-org/example-repo";
    private const string EncodedBranch = "release%2Fstable";
    private const string RepositoryJson = """
        { "id": 123, "owner": { "id": 456 }, "default_branch": "new-default" }
        """;

    [Theory]
    [InlineData(2, ApprovalCheckVerdict.Satisfied)]
    [InlineData(3, ApprovalCheckVerdict.Violated)]
    public async Task UsesThePinnedPolicyAndBranchAndReturnsTheEvidence(
        int requiredApprovals, ApprovalCheckVerdict verdict)
    {
        var job = CreateJob(requiredApprovals);
        using var http = new HttpClient(new StubGitHub(
            (RepositoryPath, HttpStatusCode.OK, RepositoryJson),
            ($"{RepositoryPath}/branches/{EncodedBranch}", HttpStatusCode.OK, """{ "name": "release/stable" }"""),
            ($"{RepositoryPath}/rules/branches/{EncodedBranch}?per_page=100", HttpStatusCode.OK, """
                [{ "type": "pull_request", "ruleset_id": 7, "ruleset_source_type": "Repository",
                   "ruleset_source": "example-org/example-repo", "parameters": { "required_approving_review_count": 2 } }]
                """),
            ($"{RepositoryPath}/branches/{EncodedBranch}/protection", HttpStatusCode.OK, """
                { "required_pull_request_reviews": { "required_approving_review_count": 1 } }
                """),
            (RepositoryPath, HttpStatusCode.OK, RepositoryJson),
            ($"{RepositoryPath}/branches/{EncodedBranch}", HttpStatusCode.OK, """{ "name": "release/stable" }""")));

        var result = await new Sc02JobRunner(new GitHubRepositoryReader(http)).RunAsync(job, InstallationToken);

        Assert.Equal(job.JobId, result.JobId);
        Assert.Equal(job.Policy.VersionId, result.PolicyVersionId);
        var run = Assert.IsType<RepositoryReadResult.ApprovalCheckRun>(result.Outcome);
        Assert.Equal(new ApprovalCheckResult(new GitHubBranchScope(123, 456, job.ResolvedBranchReference),
            verdict, requiredApprovals, 2, true, true), run.Judgment);
        Assert.Equal(7L, Assert.Single(run.Rulesets.Rules).RulesetId);
        Assert.Equal(1, run.ClassicEvidence.RequiredApprovingReviewCount);
    }

    [Fact]
    public async Task ReturnsTheFailureForTheSameJobWhenItsPinnedBranchCannotBeRead()
    {
        var job = CreateJob(2);
        using var http = new HttpClient(new StubGitHub(
            (RepositoryPath, HttpStatusCode.OK, RepositoryJson),
            ($"{RepositoryPath}/branches/{EncodedBranch}", HttpStatusCode.NotFound, "{}")));

        var result = await new Sc02JobRunner(new GitHubRepositoryReader(http)).RunAsync(job, InstallationToken);

        Assert.Equal(new Sc02JobResult(job.JobId, job.Policy.VersionId,
            new RepositoryReadResult.Rejected(RepositoryReadFailure.HttpError, HttpStatusCode.NotFound)), result);
    }

    [Fact]
    public async Task RejectsAJobWithoutAnIdentifiablePolicyVersionBeforeCallingGitHub()
    {
        var job = CreateJob(2) with { Policy = new Sc02PolicySnapshot(Guid.Empty, 2) };
        using var http = new HttpClient(new StubGitHub());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new Sc02JobRunner(new GitHubRepositoryReader(http)).RunAsync(job, InstallationToken));
    }

    private static Sc02Job CreateJob(int requiredApprovals) => new(Guid.NewGuid(),
        new GitHubRepositoryTarget("example-org", "example-repo", 123, 456), "refs/heads/release/stable",
        new Sc02PolicySnapshot(Guid.NewGuid(), requiredApprovals));

    private sealed class StubGitHub(params (string Path, HttpStatusCode Status, string Json)[] responses) : HttpMessageHandler
    {
        private readonly Queue<(string Path, HttpStatusCode Status, string Json)> remaining = new(responses);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (path, status, json) = remaining.Dequeue();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.github.com" + path, request.RequestUri?.AbsoluteUri);
            Assert.Equal(InstallationToken, request.Headers.Authorization?.Parameter);

            return Task.FromResult(new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(json)
            });
        }
    }
}
