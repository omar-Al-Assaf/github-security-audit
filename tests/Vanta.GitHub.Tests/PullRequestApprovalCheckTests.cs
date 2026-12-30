using System.Net;

namespace Vanta.GitHub.Tests;

public sealed class PullRequestApprovalCheckTests
{
    private static readonly GitHubBranchScope Main = new(123, 456, "refs/heads/main");
    private static readonly RepositoryReadResult.Rejected Unreadable =
        new(RepositoryReadFailure.HttpError, HttpStatusCode.Forbidden);

    [Theory]
    [InlineData(1, 2, 2, ApprovalCheckVerdict.Satisfied)]
    [InlineData(3, 1, 3, ApprovalCheckVerdict.Satisfied)]
    [InlineData(1, 0, 1, ApprovalCheckVerdict.Violated)]
    [InlineData(0, 0, 0, ApprovalCheckVerdict.Violated)]
    public void ComparesTheHighestProvenCountWithPolicyWhenBothSourcesAreComplete(
        int rulesetCount, int classicCount, int highest, ApprovalCheckVerdict verdict)
    {
        var rulesets = new RepositoryReadResult.BranchRules(Main,
            [Rule(1, 0), Rule(2, rulesetCount)], null);
        var classic = new RepositoryReadResult.ClassicProtection(Main, classicCount, null);

        var result = PullRequestApprovalCheck.Evaluate(Main, 2, rulesets, classic);

        Assert.Equal(new ApprovalCheckResult(Main, verdict, 2, highest, true, true), result);
    }

    [Theory]
    [InlineData(1, ApprovalCheckVerdict.Inconclusive)]
    [InlineData(2, ApprovalCheckVerdict.Satisfied)]
    public void APartialReadingOnlyDecidesTheResultIfTheKnownCountReachesTheThreshold(
        int knownCount, ApprovalCheckVerdict verdict)
    {
        var rulesets = new RepositoryReadResult.BranchRules(Main, [Rule(1, knownCount), Rule(2, null)], Unreadable);
        var classic = new RepositoryReadResult.ClassicProtection(Main, null, Unreadable);

        var result = PullRequestApprovalCheck.Evaluate(Main, 2, rulesets, classic);

        Assert.Equal(new ApprovalCheckResult(Main, verdict, 2, knownCount, false, false), result);
    }

    [Theory]
    [InlineData(false, null, ApprovalCheckVerdict.Inconclusive)]
    [InlineData(true, 0, ApprovalCheckVerdict.Violated)]
    public void ACompleteProofThatThereIsNoRequiredCountContributesZero(
        bool classicComplete, int? expectedCount, ApprovalCheckVerdict verdict)
    {
        var rulesets = new RepositoryReadResult.BranchRules(Main, [], null);
        var classic = new RepositoryReadResult.ClassicProtection(Main, null, classicComplete ? null : Unreadable);

        var result = PullRequestApprovalCheck.Evaluate(Main, 2, rulesets, classic);

        Assert.Equal(new ApprovalCheckResult(Main, verdict, 2, expectedCount, true, classicComplete), result);
    }

    [Theory]
    [InlineData(124L, 456L, "refs/heads/main")]
    [InlineData(123L, 457L, "refs/heads/main")]
    [InlineData(123L, 456L, "refs/heads/release")]
    public void DiscardsEvidenceFromADifferentScope(long repositoryId, long ownerId, string reference)
    {
        var other = new GitHubBranchScope(repositoryId, ownerId, reference);
        var rulesets = new RepositoryReadResult.BranchRules(other, [Rule(1, 9)], null);
        var classic = new RepositoryReadResult.ClassicProtection(Main, 1, null);

        var result = PullRequestApprovalCheck.Evaluate(Main, 2, rulesets, classic);

        Assert.Equal(new ApprovalCheckResult(Main, ApprovalCheckVerdict.Inconclusive, 2, 1, false, true), result);
    }

    [Fact]
    public void RetainsSufficientProofWhenTheOtherSourceIsFromTheWrongBranch()
    {
        var rulesets = new RepositoryReadResult.BranchRules(Main, [Rule(1, 2)], null);
        var classic = new RepositoryReadResult.ClassicProtection(Main with { Reference = "refs/heads/release" }, 5, null);

        var result = PullRequestApprovalCheck.Evaluate(Main, 2, rulesets, classic);

        Assert.Equal(new ApprovalCheckResult(Main, ApprovalCheckVerdict.Satisfied, 2, 2, true, false), result);
    }

    [Fact]
    public void ExcludesContradictoryObservationsOfTheSameRuleFromTheJudgment()
    {
        var rulesets = new RepositoryReadResult.BranchRules(Main, [Rule(1, 1), Rule(1, 3), Rule(2, 1)], null);
        var classic = new RepositoryReadResult.ClassicProtection(Main, 1, null);

        var result = PullRequestApprovalCheck.Evaluate(Main, 2, rulesets, classic);

        Assert.Equal(new ApprovalCheckResult(Main, ApprovalCheckVerdict.Inconclusive, 2, 1, false, true), result);
    }

    private static AppliedBranchRule Rule(long id, int? count) => new("pull_request", id, "Repository", "org/repo", count);
}
