using System.Text.Json;
using Vanta.GitHub;
using Vanta.Persistence;
using Vanta.Worker;

namespace Vanta.Worker.Tests;

public sealed class RepairPlannerTests
{
    private const string Branch = "refs/heads/main";
    private static readonly RepairObjectives Initial = new([new(1, "example", "ForcePush", false)],
        true, [], true, true, 2, 100, 5);

    [Theory]
    [InlineData("permissionMissing", "Incomplete")]
    [InlineData("unsupported", "Unsupported")]
    [InlineData("contradiction", "Contradictory")]
    [InlineData("fixedLayers", "AlreadySatisfied")]
    [InlineData("noPermittedEdits", "NoPlanInDomain")]
    [InlineData("budgetSpent", "BudgetExpired")]
    public void DistinguishesProofFailuresAndSearchOutcomes(string scenario, string expected)
    {
        var objectives = scenario switch
        {
            "contradiction" => Initial with { Goals = [.. Initial.Goals, new(1, "example", "ForcePush", true)] },
            "noPermittedEdits" => Initial with { AllowNewRuleset = false },
            "budgetSpent" => Initial with { MaxCandidates = 1 },
            _ => Initial
        };
        var evidence = new RepairModelRead(scenario == "unsupported" ? "ClassicProtectionOutsideRepairModel" : null,
            scenario == "unsupported",
            scenario == "fixedLayers" ? [new(5, false, false, false, false, true)] : [],
            scenario == "permissionMissing" ? new Dictionary<long, bool>() : new Dictionary<long, bool> { [1] = true }, []);

        var result = RepairPlanner.Plan(Branch, objectives, evidence, default);
        Assert.Equal(expected, result.Status);
        Assert.Empty(result.Edits);
        if (scenario == "budgetSpent")
            Assert.Equal(1, result.CandidatesChecked);
    }

    [Fact]
    public void ChoosesTheLeastCostExactLocalLayerAndPreservesAnAllowedOperation()
    {
        var objectives = Initial with { EditableRulesetIds = [2, 3, 4],
            Goals = [.. Initial.Goals, new(1, "example", "FastForward", true)] };
        var read = new RepairModelRead(null, false,
            [new(2, false, true, false, false, false), new(3, true, false, false, false, false),
             new(4, true, true, false, false, false)], new Dictionary<long, bool> { [1] = true }, []);

        var plan = RepairPlanner.Plan(Branch, objectives, read, default);
        Assert.Equal("Repaired", plan.Status);
        Assert.Equal(new RepairEdit(4, Branch, false, true), Assert.Single(plan.Edits));
        Assert.Equal(new RepairCost(1, 0, 1), plan.Cost);
        Assert.False(plan.After[0].Allowed);
        Assert.True(plan.After[1].Allowed);
    }

    [Fact]
    public void UsesSeparateAlwaysBypassLayersToPreserveThreeDifferentActorDecisions()
    {
        var objectives = Initial with
        {
            EditableRulesetIds = [2, 3], AllowRequirePullRequest = false, Goals =
            [new(1, "first", "ForcePush", false), new(2, "second", "ForcePush", false), new(3, "third", "ForcePush", true)]
        };
        var evidence = new RepairModelRead(null, false,
            [new(2, true, true, false, false, false, [2, 3]), new(3, true, true, false, false, false, [1, 3])],
            new Dictionary<long, bool> { [1] = true, [2] = true, [3] = true }, []);

        var plan = RepairPlanner.Plan(Branch, objectives, evidence, default);
        Assert.Equal("Repaired", plan.Status);
        Assert.Equal(new RepairCost(2, 0, 2), plan.Cost);
        Assert.Equal(new long?[] { 2, 3 }, plan.Edits.Select(edit => edit.RulesetId));
        Assert.Equal(new bool?[] { false, false, true }, plan.After.Select(goal => goal.Allowed));
        Assert.Equal("NoPlanInDomain", RepairPlanner.Plan(Branch, objectives with { MaxWrites = 1 }, evidence, default).Status);
    }

    [Fact]
    public void DoesNotSubstituteOneApprovalForAReferencePolicyRequiringTwo()
    {
        var objectives = Initial with { Goals = [new(1, "example", "PullRequestUnapproved", false)] };
        var evidence = new RepairModelRead(null, false, [], new Dictionary<long, bool> { [1] = true }, []);
        var basis = new RepairBasis("SC-02", "Violated", JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement(2));

        var plan = RepairPlanner.Plan(Branch, objectives, evidence, default, basis);
        Assert.Equal("NoPlanInDomain", plan.Status);
        Assert.Empty(plan.Edits);
    }
}
