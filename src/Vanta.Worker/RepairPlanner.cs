using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vanta.GitHub;
using Vanta.Persistence;

namespace Vanta.Worker;

public sealed record RepairDecisionSource(long? RulesetId, string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long[]? TeamIds = null);
public sealed record RepairDecision(long UserId, string Operation, bool RequiredAllowed, bool? Allowed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RepairDecisionSource>? Sources = null);
public sealed record RepairSideEffect(long UserId, string Operation, bool BeforeAllowed, bool AfterAllowed);
public sealed record RepairOrderConstraint(string Rule, long? UserId = null, string? Operation = null,
    bool? RequiredAllowed = null, int? MinimumReviews = null);
public sealed record RepairAlternative(RepairCost Cost, int AdditionalDenials, long?[] Rulesets);
public sealed record RepairEdit(long? RulesetId, string Branch, bool AddPullRequestWithOneApproval, bool AddForcePushBlock,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SetPullRequestApprovals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RemovePullRequest = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RemoveForcePushBlock = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long[]? RemoveAlwaysBypassTeamIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AddDeletionBlock = false);
public sealed record RepairPlanResult(string Status, string Reason, IReadOnlyList<RepairDecision> Before,
    IReadOnlyList<RepairDecision> After, IReadOnlyList<RepairEdit> Edits, int CandidatesChecked, IReadOnlyList<BranchRestrictionRead> Reads,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RepairSideEffect>? SideEffects = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RepairDecision[]>? StepEffects = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<int, RepairOrderConstraint>? OrderConstraints = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RepairAlternative? ComparedAlternative = null)
{
    public RepairCost? Cost => Status is "Repaired" or "AlreadySatisfied"
        ? RepairPlanner.CountCost(Edits) : null;
}
public sealed record RepairCost(int Writes, int NewRulesets, int ChangedRules);

public static class RepairPlanner
{
    private static readonly string[] Operations = ["FastForward", "ForcePush", "PullRequestApproved", "PullRequestUnapproved"];

    private static bool MatchesBasis(RepairBasis basis, RepairModelRead evidence) => basis.CheckId switch
    {
        "SC-01" or "SC-03" when basis.Observed is { ValueKind: JsonValueKind.True or JsonValueKind.False } stored =>
            stored.GetBoolean() == evidence.Layers.Any(layer => basis.CheckId == "SC-01"
                ? layer.RequiresPullRequest : layer.BlocksForcePush),
        "SC-04" => basis.Observed is { ValueKind: JsonValueKind.True or JsonValueKind.False } deletion
            && deletion.GetBoolean() == evidence.Layers.Any(layer => layer.BlocksDeletion),
        "SC-02" when basis.Observed is { ValueKind: JsonValueKind.Number } stored =>
            stored.GetInt32() == MaximumReviews(evidence),
        "SC-10" => MatchesBypassBasis(basis, evidence),
        _ => true
    };

    private static int MaximumReviews(RepairModelRead evidence) => evidence.Layers.Select(layer => layer.ReviewCount).DefaultIfEmpty().Max();

    private static bool MatchesBypassBasis(RepairBasis basis, RepairModelRead evidence)
    {
        if (basis.Observed is not { ValueKind: JsonValueKind.Array } stored || stored.GetArrayLength() != evidence.Layers.Count)
            return false;
        if (basis.Verdict == "NotApplicable")
            return evidence.Layers.Count == 0;
        if (basis.Verdict is not ("Satisfied" or "Violated") || evidence.Layers.Count == 0)
            return false;

        // The repair reader confirms the detail reads before returning a complete model.
        var current = evidence.Reads.Where(read => read.Source == "RulesetDetails")
            .Select(read => read.Fields).ToLookup(fields => Number(Field(fields, "id")));
        var seen = new HashSet<long>();
        foreach (var group in stored.EnumerateArray())
        {
            if (Number(Field(group, "rulesetId")) is not { } id || !seen.Add(id)
                || String(Field(group, "listState")) != "Visible" || !evidence.Layers.Any(layer => layer.RulesetId == id))
                return false;
            var detail = current[id].LastOrDefault();
            if (String(Field(group, "sourceType")) != String(Field(detail, "sourceType"))
                || !string.Equals(String(Field(group, "source")), String(Field(detail, "source")), StringComparison.OrdinalIgnoreCase))
                return false;
            var oldActors = Field(group, "bypassActors");
            var newActors = Field(detail, "bypassActors");
            if (oldActors.ValueKind != JsonValueKind.Array || newActors.ValueKind != JsonValueKind.Array
                || !oldActors.EnumerateArray().Select(Actor).Order().SequenceEqual(newActors.EnumerateArray().Select(Actor).Order()))
                return false;
            var oldRules = Field(group, "applicableRuleTypes");
            var newRules = Field(detail, "rules");
            if (oldRules.ValueKind != JsonValueKind.Array || newRules.ValueKind != JsonValueKind.Array
                || !oldRules.EnumerateArray().Select(String).ToHashSet().SetEquals(newRules.EnumerateArray().Select(rule => String(Field(rule, "type")))))
                return false;
        }
        return true;

        static JsonElement Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(name, out var property) ? property : default;
        static string? String(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static long? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
        static (string? Type, long? Id, string? Mode) Actor(JsonElement value) =>
            (String(Field(value, "actorType")), Number(Field(value, "actorId")), String(Field(value, "bypassMode")));
    }

    public static RepairPlanResult Plan(string branch, RepairObjectives objectives, RepairModelRead evidence,
        CancellationToken token, RepairBasis? basis = null)
    {
        if (objectives.HasConflictingGoals)
            return new("Contradictory", "ConflictingGoals", [], [], [], 0, evidence.Reads);
        if (basis is not null && evidence.Limitation is null)
        {
            if (basis is { CheckId: "SC-10", Observed: null })
                evidence = evidence with { Limitation = "AssessmentBypassEvidenceIncomplete" };
            else if (basis is { CheckId: "SC-04", Observed: null })
                evidence = evidence with { Limitation = "AssessmentDeletionEvidenceIncomplete" };
            else if (!MatchesBasis(basis, evidence))
                evidence = evidence with { Limitation = "AssessmentEvidenceChanged" };
            else if (basis is { CheckId: "SC-02", Expected.ValueKind: JsonValueKind.Number } && basis.Expected.GetInt32() > 10)
            {
                if (objectives.Goals.Any(goal => RepairObjectives.ReviewCount(goal.Operation) >= 0))
                    evidence = evidence with { Limitation = "ApprovalPolicyOutsideRepairModel", Unsupported = true };
                else
                    objectives = objectives with { AllowRequirePullRequest = false, AllowRemovePullRequest = false };
            }
        }
        var before = Evaluate(objectives, evidence);
        if (evidence.Limitation is { } limitation)
            return new(evidence.Unsupported ? "Unsupported" : "Incomplete", limitation, before, [], [], 0, evidence.Reads);
        if (before.Any(goal => goal.Operation == "DeleteBranch" && goal.Allowed is null && evidence.IsDefaultBranch is null))
            return new("Incomplete", "DefaultBranchStatusUnverified", before, [], [], 0, evidence.Reads);
        if (before.Any(goal => goal.Allowed is null))
            return new("Incomplete", "ActorEligibilityUnverified", before, [], [], 0, evidence.Reads);
        if (before.Any(goal => goal.RequiredAllowed && evidence.CanWrite[goal.UserId] == false))
            return new("NoPlanInDomain", "WriteRoleOutsideEditDomain", before, [], [], 0, evidence.Reads);
        if (evidence.IsDefaultBranch == true && before.Any(goal => goal.Operation == "DeleteBranch" && goal.RequiredAllowed))
            return new("NoPlanInDomain", "CannotDeleteDefaultBranch", before, [], [], 0, evidence.Reads);
        // SC-04 asks about the configured protection. GitHub's separate default-ref restriction does not satisfy it.
        bool requireDeletionRule = basis?.CheckId == "SC-04" && objectives.Goals.Any(goal => goal.Operation == "DeleteBranch" && !goal.Allow);
        var policyReviews = basis is { CheckId: "SC-02", Expected.ValueKind: JsonValueKind.Number } ? basis.Expected.GetInt32() : 0;
        var originalReviews = MaximumReviews(evidence);
        var protectedReviews = Math.Min(originalReviews, Math.Max(policyReviews, basis?.Policy?.Reviews ?? 0));
        // A PR-goal plan on a numeric policy must satisfy that policy as well as its individual operation goals.
        var finalReviews = objectives.Goals.Any(goal => RepairObjectives.ReviewCount(goal.Operation) >= 0)
            ? Math.Max(policyReviews, protectedReviews) : protectedReviews;
        if (before.All(goal => goal.Allowed == goal.RequiredAllowed) && originalReviews >= finalReviews
            && (!requireDeletionRule || evidence.Layers.Any(layer => layer.BlocksDeletion)))
            return new("AlreadySatisfied", "GoalsAlreadySatisfied", before, before, [], 0, evidence.Reads);

        var budget = Stopwatch.StartNew();
        var tested = 0;
        var rejectedUnsafe = false;
        IReadOnlyList<RepairEdit>? best = null;
        RepairAlternative? displacedPlan = null;
        (int NewRulesets, int ChangedRules, int AdditionalDenials) bestCost = default;
        var requested = objectives.Goals.GroupBy(goal => (goal.UserId, goal.Operation))
            .ToDictionary(group => group.Key, group => group.First().Allow);
        var maxCount = Math.Max(originalReviews, objectives.AllowedPullRequestApprovals?.DefaultIfEmpty().Max() ?? 1);
        var operations = Operations.Concat(RepairObjectives.MergeOperations.Skip(2).Take(Math.Max(0, maxCount - 1)))
            .Concat(objectives.Goals.Select(goal => goal.Operation)).Distinct().ToArray();
        var initial = (from actor in evidence.CanWrite.Keys from op in operations select (UserId: actor, Operation: op))
            .ToDictionary(key => key, key => Allowed(evidence, key.UserId, key.Operation, []));
        var protectedDecisions = initial.Where(pair => requested.TryGetValue(pair.Key, out var desired)
            ? pair.Value == desired : pair.Value == false).ToArray();
        var layers = evidence.Layers.Where(layer => layer.OwnedByRepository && layer.ExactBranch
            && objectives.EditableRulesetIds.Contains(layer.RulesetId)).OrderBy(layer => layer.RulesetId).Cast<RepairRuleLayer?>();
        var preservePullRequest = basis is { CheckId: "SC-01", Verdict: "Satisfied", Expected.ValueKind: JsonValueKind.True }
            || basis?.Policy?.PullRequest == true && evidence.Layers.Any(layer => layer.RequiresPullRequest);
        var preserveForceBlock = basis is { CheckId: "SC-03", Verdict: "Satisfied", Expected.ValueKind: JsonValueKind.True }
            || basis?.Policy?.ForceBlock == true && evidence.Layers.Any(layer => layer.BlocksForcePush);
        var choices = layers.Concat(objectives.AllowNewRuleset ? [null] : [])
            .Select(layer => (Layer: layer, Edits: AvailableEdits(branch, objectives, layer)))
            .Where(group => group.Edits.Any()).ToArray();
        if (choices.Length == 0 || objectives.MaxWrites == 0)
            return new("NoPlanInDomain", "NoAuthorizedWrite", before, [], [], 0, evidence.Reads);
        var selected = new List<RepairEdit>();
        for (var writes = 1; writes <= Math.Min(objectives.MaxWrites, choices.Length); writes++)
        {
            if (!(writes == 1 ? SearchSingleWrite() : Search(0, writes)) || !HasTime())
                return new("BudgetExpired", "SearchBudgetExpired", before, [], [], tested, evidence.Reads);
            if (best is not null)
            {
                var sideEffects = initial.Where(pair => !requested.ContainsKey(pair.Key))
                    .Select(pair => new RepairSideEffect(pair.Key.UserId, pair.Key.Operation, pair.Value!.Value,
                        Allowed(evidence, pair.Key.UserId, pair.Key.Operation, best)!.Value))
                    .Where(effect => effect.BeforeAllowed != effect.AfterAllowed).ToArray();
                // Replay the selected order, recording only goals whose decision changes at this save.
                var stepEffects = new List<RepairDecision[]>();
                var previous = before;
                var prefix = new List<RepairEdit>();
                var orderConstraints = new Dictionary<int, RepairOrderConstraint>();
                bool checkOrder = best.Count > 1 && best.Any(CanLoosen);
                for (int i = 0; i < best.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    // Test only the adjacent alternative at this prefix. Any witness is specific to that swap.
                    if (checkOrder && i + 1 < best.Count)
                    {
                        prefix.Add(best[i + 1]);
                        if (BrokenProtection(prefix) is { } broken) orderConstraints.Add(i + 1, broken);
                        prefix.RemoveAt(prefix.Count - 1);
                    }
                    prefix.Add(best[i]);
                    var current = Evaluate(objectives, evidence, prefix);
                    stepEffects.Add(current.Where((decision, index) => decision.Allowed != previous[index].Allowed).ToArray());
                    previous = current;
                }
                var reason = requireDeletionRule && evidence.IsDefaultBranch == true && best.Any(edit => edit.AddDeletionBlock)
                    ? "ConfiguredDeletionRuleRequiredOnDefaultBranch" : "GoalsMetWithinApprovedEditDomain";
                return new("Repaired", reason, before, previous,
                    best, tested, evidence.Reads, sideEffects, stepEffects, orderConstraints.Count == 0 ? null : orderConstraints, displacedPlan);
            }
        }
        return new("NoPlanInDomain", rejectedUnsafe ? "ProtectedDecisionsWouldChange" : "NoPlanInSupportedEditDomain",
            before, [], [], tested, evidence.Reads);

        bool SearchSingleWrite()
        {
            // For a single save, swapping two editable layers with the same restrictions and
            // no exceptions preserves every modeled decision, edit permission and cost.
            // Keep the first actual layer for provenance. Multi-save ordering still enumerates both.
            var interchangeable = new HashSet<Controls>();
            foreach (var (layer, edits) in choices)
            {
                if (!HasTime())
                    return false;
                if (layer is { } local && local.BypassedUserIds is not { Count: > 0 }
                    && local.BypassTeamMembers is not { Count: > 0 } && local.PullRequestBypassTeams is not { Count: > 0 }
                    && !interchangeable.Add(Apply(local, null))) continue;
                // In a one-write plan every other layer is fixed. Derive which decisions this write must supply.
                var fixedModel = evidence with { Layers = evidence.Layers.Where(other => other.RulesetId != layer?.RulesetId).ToArray() };
                var requiredHere = requested.Where(pair => Allowed(fixedModel, pair.Key.UserId, pair.Key.Operation, []) == true)
                    .ToArray();
                if (requested.Count(pair => pair.Value) != requiredHere.Count(pair => pair.Value))
                    continue;
                var deniedOutsideGoals = protectedDecisions.Where(pair => !requested.ContainsKey(pair.Key)
                    && Allowed(fixedModel, pair.Key.UserId, pair.Key.Operation, []) == true).ToArray();

                foreach (var edit in edits)
                {
                    if (!HasTime())
                        return false;
                    if (!requiredHere.All(pair => LayerBlocks(layer, edit, pair.Key.UserId, pair.Key.Operation) != pair.Value))
                        continue;
                    if (deniedOutsideGoals.Any(pair => !LayerBlocks(layer, edit, pair.Key.UserId, pair.Key.Operation)))
                    {
                        rejectedUnsafe = true;
                        continue;
                    }
                    selected.Add(edit);
                    var complete = EvaluateCandidate();
                    selected.RemoveAt(selected.Count - 1);
                    if (!complete)
                        return false;
                }
            }
            return true;
        }

        bool EvaluateCandidate()
        {
            if (!SpendCandidate())
                return false;
            if (!objectives.Goals.All(goal => Allowed(evidence, goal.UserId, goal.Operation, selected) == goal.Allow))
                return true;
            var controls = EffectiveControls(evidence, selected);
            if (BrokenProtection(selected) is not null || !controls.Any(control => control.Reviews >= finalReviews)
                || requireDeletionRule && !controls.Any(control => control.BlocksDeletion))
            {
                rejectedUnsafe = true;
                return true;
            }
            var cost = CountCost(selected);
            if (best is not null && (cost.NewRulesets, cost.ChangedRules).CompareTo((bestCost.NewRulesets, bestCost.ChangedRules)) > 0)
                return true;
            var denials = initial.Count(pair => pair.Value == true && !requested.ContainsKey(pair.Key)
                && Allowed(evidence, pair.Key.UserId, pair.Key.Operation, selected) == false);
            var rank = (cost.NewRulesets, cost.ChangedRules, denials);
            if (best is not null && rank.CompareTo(bestCost) >= 0)
                return true;
            var ordered = selected.ToArray();
            if (selected.Count > 1 && selected.Any(CanLoosen))
            {
                var prefix = new List<RepairEdit>();
                if (!FindSafeOrder(prefix, new bool[selected.Count], out var order))
                    return false;
                if (order is null)
                {
                    rejectedUnsafe = true;
                    return true;
                }
                ordered = order;
            }
            if (best is not null)
                displacedPlan = new(CountCost(best), bestCost.AdditionalDenials, best.Select(edit => edit.RulesetId).ToArray());
            best = ordered;
            bestCost = rank;
            return true;
        }

        bool Search(int start, int remaining)
        {
            if (remaining == 0)
                return EvaluateCandidate();
            if (!HasTime())
                return false;
            for (var i = start; i <= choices.Length - remaining; i++)
                foreach (var edit in choices[i].Edits)
                {
                    selected.Add(edit);
                    var complete = Search(i + 1, remaining - 1);
                    selected.RemoveAt(selected.Count - 1);
                    if (!complete)
                        return false;
                }
            return true;
        }

        RepairOrderConstraint? BrokenProtection(IReadOnlyList<RepairEdit> prefix)
        {
            foreach (var (key, expected) in protectedDecisions)
                if (Allowed(evidence, key.UserId, key.Operation, prefix) != expected)
                    return new("ActorOperation", key.UserId, key.Operation, expected);
            var controls = EffectiveControls(evidence, prefix);
            if (!controls.Any(control => control.Reviews >= protectedReviews))
                return new("SC-02", MinimumReviews: protectedReviews);
            if (preservePullRequest && !controls.Any(control => control.PullRequest)) return new("SC-01");
            if (preserveForceBlock && !controls.Any(control => control.ForceBlock)) return new("SC-03");
            return null;
        }

        bool CanLoosen(RepairEdit edit) => edit.RemovePullRequest || edit.RemoveForcePushBlock
            || edit.SetPullRequestApprovals is int count && evidence.Layers.Any(layer => layer.RulesetId == edit.RulesetId && layer.ReviewCount > count);

        bool HasTime()
        {
            token.ThrowIfCancellationRequested();
            return budget.Elapsed < TimeSpan.FromSeconds(objectives.MaxSeconds);
        }

        bool SpendCandidate()
        {
            if (!HasTime() || tested >= objectives.MaxCandidates)
                return false;
            tested++;
            return true;
        }

        bool FindSafeOrder(List<RepairEdit> prefix, bool[] used, out RepairEdit[]? order)
        {
            order = null;
            if (!HasTime())
                return false;
            if (prefix.Count == selected.Count - 1)
            {
                // The full set was already checked; only proper prefixes need re-evaluation.
                order = [.. prefix, selected[Array.IndexOf(used, false)]];
                return true;
            }
            for (var index = 0; index < selected.Count; index++)
            {
                if (used[index])
                    continue;
                if (!SpendCandidate())
                    return false;
                prefix.Add(selected[index]);
                used[index] = true;
                var complete = BrokenProtection(prefix) is not null || FindSafeOrder(prefix, used, out order);
                used[index] = false;
                prefix.RemoveAt(prefix.Count - 1);
                if (!complete || order is not null)
                    return complete;
            }
            return true;
        }
    }

    private static IEnumerable<RepairEdit> AvailableEdits(string branch, RepairObjectives objectives, RepairRuleLayer? layer)
    {
        var unchanged = new RepairEdit(layer?.RulesetId, branch, false, false);
        var prEdits = new List<RepairEdit> { unchanged };
        var addForce = objectives.AllowBlockForcePush && layer?.BlocksForcePush != true;
        var removeForce = objectives.AllowRemoveForcePushBlock && layer?.BlocksForcePush == true;
        var addDeletion = objectives.AllowBlockDeletion && layer?.BlocksDeletion != true
            && objectives.Goals.Any(goal => goal.Operation == "DeleteBranch" && !goal.Allow);
        var counts = objectives.AllowedPullRequestApprovals;
        var hasPr = layer?.RequiresPullRequest == true;
        if (objectives.AllowRequirePullRequest)
        {
            if ((!hasPr || layer?.ReviewCount == 1 && objectives.AllowLowerPullRequestApprovals) && counts?.Contains(0) == true)
                prEdits.Add(unchanged with { SetPullRequestApprovals = 0 });
            if (!hasPr && (counts is null || counts.Contains(1)))
                prEdits.Add(unchanged with { AddPullRequestWithOneApproval = true });
            if (hasPr && layer?.ReviewCount == 0 && counts?.Contains(1) == true)
                prEdits.Add(unchanged with { SetPullRequestApprovals = 1 });
            foreach (var threshold in (counts ?? []).Distinct().Order())
                if (threshold > 1 && threshold > (layer?.ReviewCount ?? 0)
                    || hasPr && objectives.AllowLowerToSelectedThresholds && threshold < layer!.ReviewCount
                        && !(threshold == 0 && layer.ReviewCount == 1 && objectives.AllowLowerPullRequestApprovals))
                    prEdits.Add(unchanged with { SetPullRequestApprovals = threshold });
        }
        if (hasPr && objectives.AllowRemovePullRequest)
            prEdits.Add(unchanged with { RemovePullRequest = true });

        // Historic bypass authorizations covered updates and merges, not the ref lifecycle.
        var removableTeams = layer is { RestrictsCreation: true } or { BlocksDeletion: true } ? [] :
            layer?.BypassTeamMembers?.Where(team => team.Value.Length > 0).Select(team => team.Key)
                .Intersect(objectives.RemovableBypassTeamIds ?? []).Order().ToArray() ?? [];
        foreach (var teams in TeamSubsets(removableTeams))
            foreach (var pr in prEdits)
            {
                var edit = pr with { RemoveAlwaysBypassTeamIds = teams };
                if (pr != unchanged || teams is not null)
                    yield return edit;
                if (addDeletion)
                    yield return edit with { AddDeletionBlock = true };
                if (addForce || removeForce)
                {
                    var forceEdit = edit with { AddForcePushBlock = addForce, RemoveForcePushBlock = removeForce };
                    yield return forceEdit;
                    if (addDeletion) yield return forceEdit with { AddDeletionBlock = true };
                }
            }
    }

    private static IEnumerable<long[]?> TeamSubsets(long[] teams)
    {
        yield return null;
        var included = new bool[teams.Length];
        while (true)
        {
            var index = 0;
            while (index < teams.Length && included[index])
                included[index++] = false;
            if (index == teams.Length)
                yield break;
            included[index] = true;
            yield return teams.Where((_, position) => included[position]).ToArray();
        }
    }

    public static IReadOnlyList<RepairDecision> Evaluate(RepairObjectives objectives, RepairModelRead evidence,
        IReadOnlyList<RepairEdit>? changes = null)
    {
        return objectives.Goals.Select(goal =>
        {
            var sources = new List<RepairDecisionSource>();
            var allowed = Allowed(evidence, goal.UserId, goal.Operation, changes ?? [], sources);
            return new RepairDecision(goal.UserId, goal.Operation, goal.Allow, allowed, sources.Count == 0 ? null : sources);
        }).ToArray();
    }

    private static bool? Allowed(RepairModelRead evidence, long actor, string operation,
        IReadOnlyList<RepairEdit> changes, List<RepairDecisionSource>? sources = null)
    {
        if (evidence.Limitation is not null || !evidence.CanWrite.TryGetValue(actor, out var canWrite))
            return null;
        if (!canWrite)
        {
            sources?.Add(new(null, "ActorCannotWrite"));
            return false;
        }

        if (operation == "DeleteBranch" && evidence.IsDefaultBranch != false)
        {
            sources?.Add(new(null, evidence.IsDefaultBranch == true ? "CannotDeleteDefaultBranch" : "DefaultBranchStatusUnverified"));
            return evidence.IsDefaultBranch == true ? false : null;
        }
        var allowed = true;
        foreach (var layer in evidence.Layers)
        {
            var edit = FindEdit(changes, layer.RulesetId);
            if (LayerBlocks(layer, edit, actor, operation, sources))
                allowed = false;
        }
        if (LayerBlocks(null, FindEdit(changes, null), actor, operation, sources))
            allowed = false;
        return allowed && (operation is "ForcePush" or "FastForward" or "DeleteBranch" || RepairObjectives.ReviewCount(operation) >= 0);
    }

    private static bool LayerBlocks(RepairRuleLayer? layer, RepairEdit? edit, long actor, string operation,
        List<RepairDecisionSource>? sources = null)
    {
        if (Apply(layer, edit).BlockingRule(operation) is not { } rule)
            return false;
        if (RepairObjectives.ReviewCount(operation) >= 0 && layer?.PullRequestBypassTeams is { Count: > 0 } prTeams)
        {
            var matching = prTeams.Where(team => team.Value.Contains(actor)).Select(team => team.Key).ToArray();
            if (matching.Length > 0)
            {
                sources?.Add(new(layer.RulesetId, "PullRequestOnlyBypass", matching));
                return false;
            }
        }
        if (layer?.BypassTeamMembers is { } teams)
        {
            var matches = teams.Where(pair => pair.Value.Contains(actor)
                && edit?.RemoveAlwaysBypassTeamIds?.Contains(pair.Key) != true);
            if (matches.Any())
            {
                sources?.Add(new(layer.RulesetId, "AlwaysBypass", matches.Select(pair => pair.Key).Order().ToArray()));
                return false;
            }
        }
        else if (layer?.BypassedUserIds?.Contains(actor) == true)
        {
            sources?.Add(new(layer.RulesetId, "AlwaysBypass"));
            return false;
        }
        sources?.Add(new(layer?.RulesetId, rule));
        return true;
    }

    private static RepairEdit? FindEdit(IReadOnlyList<RepairEdit> changes, long? id) =>
        changes.FirstOrDefault(edit => edit.RulesetId == id);

    private static IEnumerable<Controls> EffectiveControls(RepairModelRead evidence, IReadOnlyList<RepairEdit> edits) =>
        evidence.Layers.Select(layer => Apply(layer, FindEdit(edits, layer.RulesetId))).Append(Apply(null, FindEdit(edits, null)));

    private static Controls Apply(RepairRuleLayer? layer, RepairEdit? edit)
    {
        var reviews = edit?.RemovePullRequest == true ? 0 : edit?.SetPullRequestApprovals
            ?? (edit?.AddPullRequestWithOneApproval == true ? 1 : layer?.ReviewCount ?? 0);
        var pr = edit?.RemovePullRequest != true && (reviews > 0 || layer?.RequiresPullRequest == true
            || edit?.SetPullRequestApprovals.HasValue == true);
        var force = edit?.RemoveForcePushBlock != true && (edit?.AddForcePushBlock == true || layer?.BlocksForcePush == true);
        return new(pr, reviews, force, edit?.AddDeletionBlock == true || layer?.BlocksDeletion == true);
    }

    private readonly record struct Controls(bool PullRequest, int Reviews, bool ForceBlock, bool BlocksDeletion)
    {
        public string? BlockingRule(string operation) => operation switch
        {
            "FastForward" or "ForcePush" when PullRequest => "PullRequestRequired",
            "ForcePush" when ForceBlock => "ForcePushBlocked",
            "DeleteBranch" when BlocksDeletion => "DeletionBlocked",
            _ when RepairObjectives.ReviewCount(operation) is var count && count >= 0 && count < Reviews => "ApprovalRequired",
            _ => null
        };
    }

    internal static RepairCost CountCost(IReadOnlyList<RepairEdit> edits) => new(edits.Count,
        edits.Count(edit => edit.RulesetId is null), edits.Sum(edit =>
            (edit.AddPullRequestWithOneApproval || edit.SetPullRequestApprovals.HasValue || edit.RemovePullRequest ? 1 : 0)
            + (edit.AddForcePushBlock || edit.RemoveForcePushBlock ? 1 : 0) + (edit.AddDeletionBlock ? 1 : 0) + (edit.RemoveAlwaysBypassTeamIds?.Length ?? 0)));
}
