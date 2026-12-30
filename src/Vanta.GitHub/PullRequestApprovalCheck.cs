namespace Vanta.GitHub;

public enum ApprovalCheckVerdict
{
    Satisfied,
    Violated,
    Inconclusive,
    NotApplicable
}

public sealed record ApprovalCheckResult(GitHubBranchScope Scope, ApprovalCheckVerdict Verdict,
    int RequiredApprovals, int? HighestProvenApprovals, bool RulesetsComplete, bool ClassicProtectionComplete);

public static class PullRequestApprovalCheck
{
    public static ApprovalCheckResult Evaluate(GitHubBranchScope scope, int requiredApprovals,
        RepositoryReadResult.BranchRules? rulesets, RepositoryReadResult.ClassicProtection? classicProtection)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(requiredApprovals);

        if (rulesets?.Scope != scope)
            rulesets = null;

        if (classicProtection?.Scope != scope)
            classicProtection = null;

        var classicComplete = classicProtection is { CoverageFailure: null, RequiredApprovingReviewCount: not < 0 };
        var highest = classicComplete ? classicProtection?.RequiredApprovingReviewCount : null;
        var rulesetsComplete = rulesets is { CoverageFailure: null };

        if (rulesets is not null)
        {
            var approvalRules = rulesets.Rules.Where(rule => rule.Type == "pull_request")
                .GroupBy(rule => rule.RulesetId);
            foreach (var observations in approvalRules)
            {
                var rule = observations.First();
                if (observations.Any(observation => observation != rule)
                    || rule.RequiredApprovingReviewCount is not int count || count < 0)
                {
                    rulesetsComplete = false;
                    continue;
                }

                if (highest is null || count > highest.Value)
                    highest = count;
            }
        }

        var complete = rulesetsComplete && classicComplete;
        if (complete)
            highest ??= 0;

        var verdict = ApprovalCheckVerdict.Inconclusive;
        if (highest is int provenCount && provenCount >= requiredApprovals)
            verdict = ApprovalCheckVerdict.Satisfied;
        else if (complete)
            verdict = ApprovalCheckVerdict.Violated;

        return new ApprovalCheckResult(scope, verdict, requiredApprovals, highest, rulesetsComplete, classicComplete);
    }
}
