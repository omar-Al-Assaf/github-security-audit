using System.Text.Json;
using Vanta.GitHub;
using Vanta.Persistence;
using Vanta.Worker;

namespace Vanta.Worker.Tests;

public sealed class NumericRepairTests
{
    private static string Merge(int n) => n switch { 0 => "PullRequestUnapproved", 1 => "PullRequestApproved", _ => $"PullRequestApproved{n}" };

    [Fact]
    public void IndependentTeamThresholdsMatchTheClosedFormMinimum()
    {
        // Each actor bypasses only the other team's layer. A nonzero target therefore needs
        // exactly one local save per affected actor. Counts on either side pin the exact minimum.
        foreach (int a in Enumerable.Range(0, 11))
        foreach (int b in Enumerable.Range(0, 11))
        {
            var goals = new List<RepairGoal>();
            void Target(int actor, int n)
            {
                goals.Add(new(actor, $"u{actor}", Merge(n), true));
                if (n > 0) goals.Add(new(actor, $"u{actor}", Merge(n - 1), false));
            }
            Target(1, a);
            Target(2, b);
            var objectives = new RepairObjectives([.. goals], false, [1, 2], true, false, 2, 200, 10, [.. new[] { a, b }.Distinct()]);
            var model = new RepairModelRead(null, false, [new(1, true, true, true, false, false, [2]),
                new(2, true, true, true, false, false, [1])], new Dictionary<long, bool> { [1] = true, [2] = true }, []);
            var result = RepairPlanner.Plan("refs/heads/main", objectives, model, default);
            int writes = (a > 0 ? 1 : 0) + (b > 0 ? 1 : 0);
            Assert.Equal(writes == 0 ? "AlreadySatisfied" : "Repaired", result.Status);
            Assert.Equal(writes, result.Cost!.Writes);
            foreach (var (id, count) in new[] { (1, a), (2, b) })
            {
                var edit = result.Edits.SingleOrDefault(e => e.RulesetId == id);
                Assert.Equal(count, edit?.SetPullRequestApprovals ?? 0);
            }
            for (int i = 0; i < result.Edits.Count; i++)
            {
                var effect = Assert.Single(result.StepEffects![i]);
                Assert.Equal(result.Edits[i].RulesetId, effect.UserId);
                Assert.False(effect.Allowed);
            }
        }
    }

    [Fact]
    public void PullRequestExceptionPreservesReleaseMergeWithoutGrantingDirectPush()
    {
        var team = new Dictionary<long, long[]> { [81] = [2] };
        var local = new RepairRuleLayer(7, true, true, true, false, false, PullRequestBypassTeams: team);
        var model = new RepairModelRead(null, false, [local], new Dictionary<long, bool> { [1] = true, [2] = true }, []);
        var obj = new RepairObjectives([new(1, "dev", Merge(3), false), new(1, "dev", Merge(4), true),
            new(2, "release", Merge(0), true), new(2, "release", "ForcePush", false)], false, [7], true, false, 1, 5, 5, [4]);
        var plan = RepairPlanner.Plan("refs/heads/main", obj, model, default);
        Assert.Equal("Repaired", plan.Status);
        var decision = Assert.Single(plan.After, goal => goal.UserId == 2 && goal.Operation == Merge(0));
        Assert.Equal("PullRequestOnlyBypass", Assert.Single(decision.Sources!).Reason);
        Assert.False(plan.After.Single(goal => goal.Operation == "ForcePush").Allowed);
        Assert.Equal(4, Assert.Single(plan.Edits).SetPullRequestApprovals);
        var mustBlock = obj with { Goals = [new(2, "release", Merge(0), false)], RemovableBypassTeamIds = [81] };
        Assert.Equal("NoPlanInDomain", RepairPlanner.Plan("refs/heads/main", mustBlock, model, default).Status);
    }

    [Fact]
    public void IdenticalEditableLayersNeedOneRepresentativeForOneSave()
    {
        var layers = Enumerable.Range(1, 12).Select(i => new RepairRuleLayer(i, true, true, true, false, false)).ToArray();
        var model = new RepairModelRead(null, false, layers, new Dictionary<long, bool> { [1] = true }, []);
        var obj = new RepairObjectives([new(1, "dev", Merge(4), false), new(1, "dev", Merge(5), true)], false,
            layers.Select(layer => layer.RulesetId).ToArray(), true, false, 1, 1, 5, [5]);
        var result = RepairPlanner.Plan("refs/heads/main", obj, model, default);
        Assert.Equal("Repaired", result.Status);
        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(1L, Assert.Single(result.Edits).RulesetId);
    }

    [Fact]
    public void EqualCostPlansPreferFewerAdditionalDenialsForDeclaredActors()
    {
        var local = new RepairRuleLayer(1, true, true, true, false, false);
        var model = new RepairModelRead(null, false, [local, local with { RulesetId = 2, BypassedUserIds = [2] }],
            new Dictionary<long, bool> { [1] = true, [2] = true }, []);
        var goals = new RepairObjectives([new(1, "dev", Merge(0), false), new(2, "release", "FastForward", false)],
            false, [1, 2], true, false, 1, 40, 5, [1]);
        var result = RepairPlanner.Plan("refs/heads/main", goals, model, default);
        Assert.Equal(2L, Assert.Single(result.Edits).RulesetId);
        Assert.Empty(result.SideEffects!);
        Assert.Equal(new RepairCost(1, 0, 1), result.ComparedAlternative!.Cost);
        Assert.Equal(1L, Assert.Single(result.ComparedAlternative.Rulesets));
        Assert.True(result.ComparedAlternative.AdditionalDenials > 0);
        Assert.Null(result.OrderConstraints);
    }

    [Fact]
    public void OneAuthorizedSaveCanProtectUpdatesAndDeletionWhilePreservingReleaseOperations()
    {
        var local = new RepairRuleLayer(7, true, true, false, false, false, BypassedUserIds: [2]);
        var goals = new RepairObjectives([new(1, "dev", "DeleteBranch", false), new(1, "dev", Merge(2), false),
            new(1, "dev", Merge(3), true), new(2, "release", "DeleteBranch", true), new(2, "release", Merge(0), true)],
            false, [7], true, false, 1, 50, 5, [3], AllowBlockDeletion: true);
        var evidence = new RepairModelRead(null, false, [local], new Dictionary<long, bool> { [1] = true, [2] = true }, [], IsDefaultBranch: false);
        var plan = RepairPlanner.Plan("refs/heads/release", goals, evidence, default);
        Assert.Equal(new RepairCost(1, 0, 2), plan.Cost);
        var edit = Assert.Single(plan.Edits);
        Assert.True(edit.AddDeletionBlock);
        Assert.Equal(3, edit.SetPullRequestApprovals);
        Assert.Equal(new bool?[] { false, false, true, true, true }, plan.After.Select(goal => goal.Allowed));
        Assert.Equal("NoPlanInDomain", RepairPlanner.Plan("refs/heads/release", goals with { AllowBlockDeletion = false }, evidence, default).Status);
        Assert.Equal("Incomplete", RepairPlanner.Plan("refs/heads/release", goals, evidence with { IsDefaultBranch = null }, default).Status);
        Assert.Equal("CannotDeleteDefaultBranch", RepairPlanner.Plan("refs/heads/main", goals, evidence with { IsDefaultBranch = true }, default).Reason);
    }

    [Fact]
    public void IndependentDeletionGoalsOnlyConflictWithAContradictoryDeletionGoal()
    {
        var deletion = new RepairGoal(1, "dev", "DeleteBranch", true);
        var blocked = deletion with { Allow = false };
        var spec = new RepairObjectives([deletion, new(1, "dev", "FastForward", false)], false, [], false, false, 1, 10, 5);
        Assert.Null(spec.FindConflict());
        Assert.Equal((deletion, blocked), (spec with { Goals = [.. spec.Goals, blocked] }).FindConflict());
    }

    [Fact]
    public void TwoLayerPlansMatchEnumerationOfReviewAndDeletionSettings()
    {
        // Independently enumerate the four settings per local layer: neither rule, PR(2),
        // deletion, or both. Both actors start with write access on a non-default branch.
        foreach (var (firstAlways, secondAlways, prOnly) in new[] { (0, 0, 0), (1, 2, 0), (1, 1, 0), (0, 2, 1) })
        {
            RepairRuleLayer Layer(int id, int exempt, int mergeExempt) => new(id, true, true, false, false, false,
                BypassedUserIds: exempt == 0 ? [] : [exempt], PullRequestBypassTeams: mergeExempt == 0 ? null
                    : new Dictionary<long, long[]> { [42] = [mergeExempt] });
            var model = new RepairModelRead(null, false, [Layer(1, firstAlways, prOnly), Layer(2, secondAlways, 0)],
                new Dictionary<long, bool> { [1] = true, [2] = true }, [], IsDefaultBranch: false);

            // Bits are independent required denials of merge-with-one-review and ref deletion,
            // first for actor 1 and then for actor 2. Bypass-through-PR affects just the merge bit.
            int Denials(int first, int second)
            {
                int mask = 0;
                for (int actor = 1; actor <= 2; actor++)
                {
                    bool mergeDenied = ((first & 1) != 0 && actor != firstAlways && actor != prOnly)
                        || ((second & 1) != 0 && actor != secondAlways);
                    bool deletionDenied = ((first & 2) != 0 && actor != firstAlways)
                        || ((second & 2) != 0 && actor != secondAlways);
                    mask |= ((mergeDenied ? 1 : 0) | (deletionDenied ? 2 : 0)) << (2 * (actor - 1));
                }
                return mask;
            }

            for (int desired = 0; desired < 16; desired++)
            {
                var goals = Enumerable.Range(0, 4).Select(bit => new RepairGoal(1 + bit / 2, $"u{1 + bit / 2}",
                    bit % 2 == 0 ? Merge(1) : "DeleteBranch", (desired & (1 << bit)) == 0)).ToArray();
                var candidates = from first in Enumerable.Range(0, 4) from second in Enumerable.Range(0, 4)
                    where Denials(first, second) == desired
                    let writes = (first == 0 ? 0 : 1) + (second == 0 ? 0 : 1)
                    let changes = (first & 1) + (first >> 1) + (second & 1) + (second >> 1)
                    orderby writes, changes select new RepairCost(writes, 0, changes);
                var expected = candidates.FirstOrDefault();
                var spec = new RepairObjectives(goals, false, [1, 2], true, false, 2, 100, 5, [2], AllowBlockDeletion: true);
                var plan = RepairPlanner.Plan("refs/heads/release", spec, model, default);
                Assert.Equal(expected, plan.Cost);
                if (expected is null) { Assert.Equal("NoPlanInDomain", plan.Status); continue; }
                int Settings(long id)
                {
                    var edit = plan.Edits.SingleOrDefault(change => change.RulesetId == id);
                    return (edit?.SetPullRequestApprovals == 2 ? 1 : 0) | (edit?.AddDeletionBlock == true ? 2 : 0);
                }
                Assert.Equal(desired, Denials(Settings(1), Settings(2)));
            }
        }
    }

    [Fact]
    public void LoweringRequiresSpecificAuthorityAndPreservesOtherPinnedControl()
    {
        var model = new RepairModelRead(null, false, [new(7, true, true, true, true, false, RecordedReviewCount: 5)],
            new Dictionary<long, bool> { [1] = true }, []);
        var objectives = new RepairObjectives([.. Enumerable.Range(2, 3).Select(n => new RepairGoal(1, "u", Merge(n), true))],
            false, [7], true, false, 1, 20, 5, [2]);
        string Run(RepairObjectives approved, int minimum)
        {
            var basis = new RepairBasis("SC-01", "Satisfied", JsonSerializer.SerializeToElement(true),
                JsonSerializer.SerializeToElement(true), new(true, minimum));
            return RepairPlanner.Plan("refs/heads/main", approved, model, default, basis).Status;
        }
        Assert.Equal("NoPlanInDomain", Run(objectives, 0));
        var explicitApproval = objectives with { AllowLowerToSelectedThresholds = true };
        Assert.Equal("Repaired", Run(explicitApproval, 2));
        Assert.Equal("NoPlanInDomain", Run(explicitApproval, 3));
    }
}
