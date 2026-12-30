using System.Text.Json;
using Vanta.GitHub;
using Vanta.Persistence;
using Vanta.Worker;

namespace Vanta.Worker.Tests;

public sealed class ApprovalRepairTests
{
    public const string Branch = "refs/heads/main";
    public sealed record Case(string Name, RepairRuleLayer[] Layers, RepairGoal[] Goals, int[]? Counts,
        string Before, string After, RepairCost? Cost = null, bool NewGroup = false, int? Policy = null,
        int Candidates = 100, string? Limitation = null);

    private const string Repaired = "Repaired", NoPlan = "NoPlanInDomain";
    private static readonly RepairCost Local = new(1, 0, 1);
    private static readonly RepairGoal[] AuditTrail = [Goal(1, "FastForward", false), Goal(1, "PullRequestUnapproved", true)];
    private static readonly RepairGoal[] Review = [Goal(1, "PullRequestUnapproved", false), Goal(1, "PullRequestApproved", true)];
    private static readonly RepairRuleLayer Zero = new(7, true, true, true, false, false);
    private static readonly RepairRuleLayer Empty = new(7, true, true, false, false, false);
    private static RepairGoal Goal(long actor, string operation, bool allow) => new(actor, $"user{actor}", operation, allow);

    public static IReadOnlyList<Case> Cases { get; } =
    [
        new("local PR with no approvals", [Empty], AuditTrail, [0, 1], NoPlan, Repaired, Local),
        new("new PR with no approvals", [], AuditTrail, [0], NoPlan, Repaired, new(1, 1, 1), NewGroup: true),
        new("raise existing PR minimum", [Zero], Review, [1], NoPlan, Repaired, Local, Policy: 1),
        new("reuse local instead of creating", [Zero], Review, [1], Repaired, Repaired, Local, NewGroup: true),
        new("keep team review exception", [Zero with { BypassedUserIds = [2] }],
            [.. Review, Goal(2, "PullRequestUnapproved", true)], [1], NoPlan, Repaired, Local, NewGroup: true),
        new("two overlapping team exceptions", [Zero with { BypassedUserIds = [2, 3] },
            Zero with { RulesetId = 8, BypassedUserIds = [1, 3] }],
            [.. Review, Goal(2, "PullRequestUnapproved", false), Goal(3, "PullRequestUnapproved", true)],
            [1], NoPlan, Repaired, new(2, 0, 2)),
        new("raise reviews and protect release writes", [Zero with { BypassedUserIds = [2] }, Empty with { RulesetId = 8 }],
            [.. Review, Goal(2, "FastForward", true), Goal(2, "ForcePush", false)], [1],
            NoPlan, Repaired, new(2, 0, 2)),
        new("inherited PR cannot be edited", [Zero with { OwnedByRepository = false }], Review, [1], NoPlan, NoPlan),
        new("multi branch PR cannot be edited", [Zero with { ExactBranch = false }], Review, [1], NoPlan, NoPlan),
        new("unapproved local group", [Zero with { RulesetId = 9 }], Review, [1], NoPlan, NoPlan),
        new("one approval must not be lowered", [Zero with { RequiresApproval = true }],
            [Goal(1, "PullRequestUnapproved", true)], [0], NoPlan, NoPlan),
        new("original authorization add only", [Zero], Review, null, NoPlan, NoPlan),
        new("original authorization new group", [], Review, null, Repaired, Repaired, new(1, 1, 1), NewGroup: true),
        new("zero conflicts with reference minimum", [Empty], AuditTrail, [0], NoPlan, NoPlan, Policy: 1),
        new("inherited approval and local PR for exempt team", [Zero with { OwnedByRepository = false,
            RequiresApproval = true, BypassedUserIds = [1] }, Empty with { RulesetId = 8 }],
            [.. AuditTrail, Goal(2, "PullRequestUnapproved", false)], [0], NoPlan, Repaired, Local, Policy: 1),
        new("satisfy review policy across two groups", [Zero with { BypassedUserIds = [1] }, Empty with { RulesetId = 8 }],
            [.. AuditTrail, Goal(2, "PullRequestUnapproved", false)], [0, 1], NoPlan, Repaired, new(2, 0, 2), Policy: 1),
        new("two approvals outside authorized edits", [Zero], Review, [1], NoPlan, NoPlan, Policy: 2),
        new("missing bypass evidence", [Zero], Review, [1], "Incomplete", "Incomplete", Limitation: "BypassActorsUnavailable"),
        new("conflicting goals", [Zero], [.. Review, Goal(1, "PullRequestUnapproved", true)], [1], "Contradictory", "Contradictory"),
        new("already protected", [Zero with { RequiresApproval = true }], Review, [1],
            "AlreadySatisfied", "AlreadySatisfied", new(0, 0, 0)),
        new("read-only actor cannot merge", [Empty], [Goal(4, "PullRequestApproved", true)], [0, 1], NoPlan, NoPlan),
        new("budget expires before ranking finishes", [Empty], Review, [0, 1], "BudgetExpired", "BudgetExpired", Candidates: 1)
    ];

    public static IEnumerable<object[]> Names => Cases.Select(c => new object[] { c.Name });

    [Theory]
    [InlineData(true, "[11]")]
    [InlineData(true, "[-1]")]
    [InlineData(false, "[0]")]
    public void RejectsReviewEditsOutsideTheApprovedModel(bool allowPr, string counts)
    {
        var (objectives, _, _) = Inputs(Cases[0], true);
        var json = JsonSerializer.SerializeToNode(objectives, JsonSerializerOptions.Web)!.AsObject();
        json["allowRequirePullRequest"] = allowPr;
        json["allowedPullRequestApprovals"] = System.Text.Json.Nodes.JsonNode.Parse(counts);
        Assert.Null(RepairObjectives.Parse(json.ToJsonString()));
    }

    internal static (RepairObjectives Objectives, RepairModelRead Model, RepairBasis? Basis) Inputs(Case item, bool legacy)
    {
        var original = new RepairObjectives(item.Goals, item.NewGroup, [7, 8], true, true, 2, item.Candidates, 5);
        var json = JsonSerializer.SerializeToNode(original, JsonSerializerOptions.Web)!.AsObject();
        if (!legacy && item.Counts is not null)
            json["allowedPullRequestApprovals"] = JsonSerializer.SerializeToNode(item.Counts);
        var objectives = Assert.IsType<RepairObjectives>(RepairObjectives.Parse(json.ToJsonString()));
        var model = new RepairModelRead(item.Limitation, false, item.Layers,
            new Dictionary<long, bool> { [1] = true, [2] = true, [3] = true, [4] = false }, []);
        var observed = item.Layers.Any(layer => layer.RequiresApproval) ? 1 : 0;
        var basis = item.Policy is { } policy ? new RepairBasis("SC-02", observed >= policy ? "Satisfied" : "Violated",
            JsonSerializer.SerializeToElement(observed), JsonSerializer.SerializeToElement(policy)) : null;
        return (objectives, model, basis);
    }

    [Theory, MemberData(nameof(Names))]
    public void MeetsContractAndPreservesEachManualStep(string name)
    {
        var item = Cases.Single(c => c.Name == name);
        var (objectives, model, basis) = Inputs(item, false);
        var result = RepairPlanner.Plan(Branch, objectives, model, default, basis);
        Assert.Equal(item.After, result.Status);
        Assert.Equal(item.Cost, result.Cost);
        VerifyPlan(item, result, false);
    }

    // Replay the published edits against operation sets, independently of Plan and Evaluate.
    internal static void VerifyPlan(Case item, RepairPlanResult result, bool legacy)
    {
        if (result.Status is not ("Repaired" or "AlreadySatisfied"))
        {
            Assert.Empty(result.Edits);
            Assert.Null(result.Cost);
            return;
        }
        var layers = item.Layers.ToList();
        var initiallyAllowed = Permissions(layers);
        var previous = initiallyAllowed;
        var changes = 0;
        foreach (var edit in result.Edits)
        {
            Assert.Equal(Branch, edit.Branch);
            var index = edit.RulesetId is long id ? layers.FindIndex(l => l.RulesetId == id) : layers.Count;
            if (edit.RulesetId is null)
            {
                Assert.True(item.NewGroup);
                layers.Add(new(-1, true, true, false, false, false));
            }
            var layer = layers[index];
            Assert.True(layer.OwnedByRepository && layer.ExactBranch);
            Assert.True(edit.RulesetId is null or 7 or 8);
            var wire = JsonSerializer.SerializeToElement(edit, JsonSerializerOptions.Web);
            int? count = wire.TryGetProperty("setPullRequestApprovals", out var explicitCount) ? explicitCount.GetInt32() : null;
            if (edit.AddPullRequestWithOneApproval)
            {
                Assert.Null(count);
                Assert.False(layer.RequiresPullRequest);
                count = 1;
            }
            if (count is int n)
            {
                Assert.Contains(n, legacy ? new[] { 1 } : item.Counts ?? [1]);
                Assert.False(layer.RequiresApproval);
                if (layer.RequiresPullRequest)
                    Assert.True(!legacy && item.Counts is not null && n == 1);
                layer = layer with { RequiresPullRequest = true, RequiresApproval = n == 1 };
                changes++;
            }
            if (edit.AddForcePushBlock)
            {
                Assert.False(layer.BlocksForcePush);
                layer = layer with { BlocksForcePush = true };
                changes++;
            }
            layers[index] = layer;
            var now = Permissions(layers);
            Assert.True(now.IsSubsetOf(previous));
            foreach (var goal in item.Goals.Where(g => g.Allow && initiallyAllowed.Contains((g.UserId, g.Operation))))
                Assert.Contains((goal.UserId, goal.Operation), now);
            previous = now;
        }
        Assert.Equal(new RepairCost(result.Edits.Count, result.Edits.Count(e => e.RulesetId is null), changes), result.Cost);
        if (item.Policy > 0)
            Assert.Contains(layers, layer => layer.RequiresApproval);
        Assert.Equal(item.Goals.Length, result.After.Count);
        foreach (var goal in item.Goals)
        {
            var key = (goal.UserId, goal.Operation);
            Assert.Equal(goal.Allow, previous.Contains(key));
            Assert.Equal(initiallyAllowed.Contains(key), Assert.Single(result.Before, g => (g.UserId, g.Operation) == key).Allowed);
            Assert.Equal(goal.Allow, Assert.Single(result.After, g => (g.UserId, g.Operation) == key).Allowed);
        }
    }

    private static HashSet<(long, string)> Permissions(List<RepairRuleLayer> layers)
    {
        // Actors 1..3 have write access. Actor 4 is read-only even if all protections are absent.
        var allowed = (from actor in new long[] { 1, 2, 3 }
                       from op in new[] { "FastForward", "ForcePush", "PullRequestApproved", "PullRequestUnapproved" }
                       select (actor, op)).ToHashSet();
        foreach (var layer in layers)
            allowed.RemoveWhere(p => layer.BypassedUserIds?.Contains(p.actor) != true && p.op switch
            {
                "FastForward" => layer.RequiresPullRequest,
                "ForcePush" => layer.RequiresPullRequest || layer.BlocksForcePush,
                "PullRequestUnapproved" => layer.RequiresApproval,
                _ => false
            });
        return allowed;
    }
}
