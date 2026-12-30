using Vanta.GitHub;
using Vanta.Persistence;
using Vanta.Worker;

namespace Vanta.Worker.Tests;

public sealed class TwoLayerRepairTests
{
    private sealed record Layer(int Reviews, bool ForceBlock)
    {
        // -1 permits direct updates, 0 requires a PR, 1 also requires a review.
        public int Allowed => (Reviews < 0 ? 1 : 0) | (Reviews < 0 && !ForceBlock ? 2 : 0)
            | (Reviews <= 0 ? 4 : 0) | 8;
        public int Changes(Layer other) => (Reviews != other.Reviews ? 1 : 0) + (ForceBlock != other.ForceBlock ? 1 : 0);
        public Layer Apply(RepairEdit e) => new(e.RemovePullRequest ? -1 : e.AddPullRequestWithOneApproval ? 1
            : e.SetPullRequestApprovals ?? Reviews, e.AddForcePushBlock || ForceBlock && !e.RemoveForcePushBlock);
        public RepairRuleLayer Model(int id, long[] exemptions) => new(id, true, true, Reviews >= 0,
            Reviews == 1, ForceBlock, exemptions);
    }

    [Fact]
    public void MatchesMinimumSafeSequenceForTwoWritersWithDifferentExceptions()
    {
        string[] ops = ["FastForward", "ForcePush", "PullRequestUnapproved", "PullRequestApproved"];
        var layers = (from reviews in new[] { -1, 0, 1 } from force in new[] { false, true } select new Layer(reviews, force)).ToArray();
        var states = (from a in layers from b in layers select (a, b)).ToArray();
        // Writer one bypasses layer two. Writer two is subject to both layers.
        static int Rights(Layer a, Layer b) => a.Allowed | ((a.Allowed & b.Allowed) << 4);
        var goals = (from a in layers from b in layers select a.Allowed | (b.Allowed << 4)).Distinct();
        foreach (var (first, second) in states)
            foreach (var desired in goals)
            {
                var initial = Rights(first, second);
                bool Safe(int intermediate) => ((intermediate ^ initial) & ~(initial ^ desired)) == 0;
                var costs = from pair in states
                            where Rights(pair.a, pair.b) == desired
                            where Safe(Rights(pair.a, second)) || Safe(Rights(first, pair.b))
                            let changes = first.Changes(pair.a) + second.Changes(pair.b)
                            let writes = (first == pair.a ? 0 : 1) + (second == pair.b ? 0 : 1)
                            orderby writes, changes
                            select (writes, changes);
                var expected = costs.ToArray();
                var requests = (from user in new[] { 1, 2 }
                                from i in Enumerable.Range(0, 4)
                                select new RepairGoal(user, $"user{user}", ops[i], (desired & (1 << ((user - 1) * 4 + i))) != 0)).ToArray();
                var auth = new RepairObjectives(requests, false, [1, 2], true, true, 2, 10000, 5, [0, 1], true, true, true);
                var evidence = new RepairModelRead(null, false, [first.Model(1, []), second.Model(2, [1])],
                    new Dictionary<long, bool> { { 1, true }, { 2, true } }, []);
                var result = RepairPlanner.Plan("refs/heads/main", auth, evidence, default);
                if (expected.Length == 0)
                {
                    Assert.Equal("NoPlanInDomain", result.Status);
                    continue;
                }
                Assert.Equal(initial == desired ? "AlreadySatisfied" : "Repaired", result.Status);
                Assert.Equal(expected[0], (result.Edits.Count, result.Cost!.ChangedRules));
                var left = first;
                var right = second;
                foreach (var edit in result.Edits)
                {
                    if (edit.RulesetId == 1) left = left.Apply(edit);
                    else { Assert.Equal(2L, edit.RulesetId); right = right.Apply(edit); }
                    Assert.True(Safe(Rights(left, right)));
                }
                Assert.Equal(desired, Rights(left, right));
            }
    }
}
