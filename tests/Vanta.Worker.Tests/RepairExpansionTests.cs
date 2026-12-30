using System.Text.Json;
using System.Text.Json.Nodes;
using Vanta.GitHub;
using Vanta.Persistence;
using Vanta.Worker;

namespace Vanta.Worker.Tests;

public sealed class RepairExpansionTests
{
    private const string Branch = "refs/heads/main";
    private const string Repaired = "Repaired";
    private const string NoPlan = "NoPlanInDomain";
    private static readonly Layer Pr = new(7, Pr: 0);
    private static readonly Layer Reviews = new(7, Pr: 1);
    private static readonly Layer Force = new(7, Force: true);

    public sealed record Layer(long Id, int? Pr = null, bool Force = false,
        bool Local = true, bool Exact = true, Dictionary<long, long[]>? Teams = null);

    public sealed record Scenario(string Name, Layer[] Layers, RepairGoal[] Goals, string Before, string After,
        RepairCost? Cost = null, long[]? OrderedWrites = null, long[]? RemovableTeams = null,
        bool Lower = false, bool RemovePr = false, bool RemoveForce = false, bool AddForce = false,
        int? Policy = null, bool OtherWriter = false, int Candidates = 100, string? Limitation = null);

    private static RepairGoal Goal(long user, string operation, bool allow) => new(user, $"user{user}", operation, allow);

    public static IReadOnlyList<Scenario> Cases { get; } =
    [
        new("lower reviews while keeping the pull request", [Reviews], [Goal(1, "PullRequestUnapproved", true)],
            NoPlan, Repaired, new(1, 0, 1), Lower: true),
        new("unchanged authorization cannot lower reviews", [Reviews], [Goal(1, "PullRequestUnapproved", true)], NoPlan, NoPlan),
        new("keep the approved review minimum", [Reviews], [Goal(1, "PullRequestUnapproved", true)], NoPlan, NoPlan, Lower: true, Policy: 1),
        new("remove the PR rule and replace force protection atomically", [Pr],
            [Goal(1, "FastForward", true), Goal(1, "ForcePush", false)], NoPlan, Repaired, new(1, 0, 2),
            RemovePr: true, AddForce: true),
        new("remove explicitly authorized force constraint", [Force], [Goal(1, "ForcePush", true)],
            NoPlan, Repaired, new(1, 0, 1), RemoveForce: true),
        new("do not open force push for another writer", [Force], [Goal(1, "ForcePush", true)],
            NoPlan, NoPlan, RemoveForce: true, OtherWriter: true),
        new("do not edit inherited force constraint", [Force with { Local = false }], [Goal(1, "ForcePush", true)],
            NoPlan, NoPlan, RemoveForce: true),
        new("do not edit shared PR rule", [Pr with { Exact = false }], [Goal(1, "FastForward", true)],
            NoPlan, NoPlan, RemovePr: true, AddForce: true),
        new("preserve applicable inherited layer", [Force, Force with { Id = 9, Local = false }], [Goal(1, "ForcePush", true)],
            NoPlan, NoPlan, RemoveForce: true),
        new("remove both overlapping team bypasses and keep the third", [Force with { Teams = new() { [11] = [1], [12] = [1], [13] = [2] } }],
            [Goal(1, "ForcePush", false), Goal(2, "ForcePush", true)], NoPlan, Repaired, new(1, 0, 2),
            RemovableTeams: [11, 12, 13]),
        new("one uneditable team still bypasses the rule", [Force with { Teams = new() { [11] = [1], [12] = [1] } }],
            [Goal(1, "ForcePush", false)], NoPlan, NoPlan, RemovableTeams: [11]),
        new("establish the replacement layer before loosening the first", [Pr with { Teams = new() { [11] = [2] } }, new(8)],
            [Goal(1, "FastForward", true), Goal(1, "ForcePush", false), Goal(2, "ForcePush", false)],
            NoPlan, Repaired, new(2, 0, 2), OrderedWrites: [8, 7], RemovePr: true, AddForce: true),
        new("require evidence for a team edit", [Force with { Teams = new() { [11] = [1] } }], [Goal(1, "ForcePush", false)],
            "Incomplete", "Incomplete", RemovableTeams: [11], Limitation: "BypassActorsUnavailable"),
        new("force push allow and fast forward deny are contradictory", [Force],
            [Goal(1, "ForcePush", true), Goal(1, "FastForward", false)], NoPlan, "Contradictory", RemoveForce: true),
        new("one feasible replacement fits the one candidate budget", [Pr],
            [Goal(1, "FastForward", true), Goal(1, "ForcePush", false)], NoPlan, Repaired,
            new(1, 0, 2), RemovePr: true, AddForce: true, Candidates: 1)
    ];

    public static IEnumerable<object[]> Names => Cases.Select(item => new object[] { item.Name });

    [Theory, MemberData(nameof(Names))]
    public void ReplaysTheProposedEditsAgainstAnIndependentOperationModel(string name)
    {
        var item = Cases.Single(candidate => candidate.Name == name);
        var (objectives, evidence, basis) = Inputs(item);
        var result = RepairPlanner.Plan(Branch, objectives, evidence, default, basis);
        Assert.Equal(item.After, result.Status);
        Assert.Equal(item.Cost, result.Cost);
        if (item.Candidates == 1)
            Assert.Equal(1, result.CandidatesChecked);
        if (result.Status != Repaired)
        {
            Assert.Empty(result.Edits);
            return;
        }

        var layers = item.Layers.ToDictionary(layer => layer.Id);
        var actors = evidence.CanWrite.Keys.ToArray();
        string[] operations = ["FastForward", "ForcePush", "PullRequestApproved", "PullRequestUnapproved"];
        var permissions = (from actor in actors from operation in operations select (actor, operation)).ToArray();
        var initial = permissions.ToDictionary(key => key, key => Allowed(layers.Values, key.actor, key.operation));
        var requested = item.Goals.ToDictionary(goal => (goal.UserId, goal.Operation), goal => goal.Allow);
        var changed = 0;
        foreach (var edit in result.Edits)
        {
            Assert.Equal(Branch, edit.Branch);
            var id = Assert.IsType<long>(edit.RulesetId);
            Assert.Contains(id, objectives.EditableRulesetIds);
            var layer = layers[id];
            Assert.True(layer.Local && layer.Exact);
            var wire = JsonSerializer.SerializeToElement(edit, JsonSerializerOptions.Web);
            if (Flag(wire, "removePullRequest"))
            {
                Assert.True(item.RemovePr);
                Assert.NotNull(layer.Pr);
                layer = layer with { Pr = null };
                changed++;
            }
            if (wire.TryGetProperty("setPullRequestApprovals", out var count))
            {
                Assert.True(item.Lower);
                Assert.Equal(1, layer.Pr);
                Assert.Equal(0, count.GetInt32());
                layer = layer with { Pr = 0 };
                changed++;
            }
            if (Flag(wire, "removeForcePushBlock"))
            {
                Assert.True(item.RemoveForce && layer.Force);
                layer = layer with { Force = false };
                changed++;
            }
            if (edit.AddForcePushBlock)
            {
                Assert.True(item.AddForce && !layer.Force);
                layer = layer with { Force = true };
                changed++;
            }
            if (wire.TryGetProperty("removeAlwaysBypassTeamIds", out var teams))
            {
                var retained = new Dictionary<long, long[]>(layer.Teams!);
                foreach (var team in teams.EnumerateArray().Select(value => value.GetInt64()))
                {
                    Assert.Contains(team, item.RemovableTeams!);
                    Assert.True(retained.Remove(team));
                    changed++;
                }
                layer = layer with { Teams = retained };
            }
            layers[id] = layer;
            foreach (var key in permissions)
            {
                var now = Allowed(layers.Values, key.actor, key.operation);
                if (requested.TryGetValue(key, out var desired))
                {
                    if (initial[key] == desired)
                        Assert.Equal(desired, now);
                }
                else if (!initial[key])
                    Assert.False(now);
            }
        }
        foreach (var (key, required) in requested)
        {
            Assert.Equal(required, Allowed(layers.Values, key.UserId, key.Operation));
            Assert.Equal(initial[key], Assert.Single(result.Before, item => (item.UserId, item.Operation) == key).Allowed);
            Assert.Equal(required, Assert.Single(result.After, item => (item.UserId, item.Operation) == key).Allowed);
        }
        Assert.Equal(new RepairCost(result.Edits.Count, 0, changed), result.Cost);
        if (item.OrderedWrites is { } order)
        {
            Assert.Equal(order.Select(id => (long?)id), result.Edits.Select(edit => edit.RulesetId));
            // Removing the PR rule first would temporarily restore force push to writer one.
            Assert.Equal(new RepairOrderConstraint("ActorOperation", 1, "ForcePush", false), result.OrderConstraints![1]);
        }
    }

    private static (RepairObjectives, RepairModelRead, RepairBasis?) Inputs(Scenario item)
    {
        var original = new RepairObjectives(item.Goals, false, [7, 8, 9], item.Lower, item.AddForce, 2, item.Candidates, 5);
        var spec = JsonSerializer.SerializeToNode(original, JsonSerializerOptions.Web)!.AsObject();
        if (item.Lower)
        {
            spec["allowedPullRequestApprovals"] = new JsonArray(0);
            spec["allowLowerPullRequestApprovals"] = true;
        }
        if (item.RemovePr)
            spec["allowRemovePullRequest"] = true;
        if (item.RemoveForce)
            spec["allowRemoveForcePushBlock"] = true;
        if (item.RemovableTeams is { } teams)
            spec["removableBypassTeamIds"] = JsonSerializer.SerializeToNode(teams);
        var objectives = Assert.IsType<RepairObjectives>(RepairObjectives.Parse(spec.ToJsonString()));
        var model = item.Layers.Select(layer => JsonSerializer.Deserialize<RepairRuleLayer>(
            JsonSerializer.Serialize(new
            {
                RulesetId = layer.Id, OwnedByRepository = layer.Local, ExactBranch = layer.Exact,
                RequiresPullRequest = layer.Pr.HasValue, RequiresApproval = layer.Pr == 1, BlocksForcePush = layer.Force,
                BypassedUserIds = layer.Teams?.Values.SelectMany(team => team).Distinct().ToArray(),
                BypassTeamMembers = layer.Teams
            }), JsonSerializerOptions.Web)!).ToArray();
        var actors = item.Goals.Select(goal => goal.UserId).Distinct().ToDictionary(actor => actor, _ => true);
        if (item.OtherWriter)
            actors.TryAdd(2, true);
        var evidence = new RepairModelRead(item.Limitation, false, model, actors, []);
        var basis = item.Policy is { } minimum ? new RepairBasis("SC-02", "Satisfied", JsonSerializer.SerializeToElement(1),
            JsonSerializer.SerializeToElement(minimum)) : null;
        return (objectives, evidence, basis);
    }

    private static bool Flag(JsonElement wire, string field) => wire.TryGetProperty(field, out var flag) && flag.GetBoolean();

    private static bool Allowed(IEnumerable<Layer> layers, long actor, string operation) =>
        !layers.Any(layer => layer.Teams?.Values.Any(team => team.Contains(actor)) != true && operation switch
        {
            "FastForward" => layer.Pr.HasValue,
            "ForcePush" => layer.Pr.HasValue || layer.Force,
            "PullRequestUnapproved" => layer.Pr > 0,
            _ => false
        });
}
