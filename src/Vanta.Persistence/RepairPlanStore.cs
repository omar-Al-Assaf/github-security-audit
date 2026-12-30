using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record RepairGoal(long UserId, string Login, string Operation, bool Allow);

public sealed record RepairObjectives(RepairGoal[] Goals, bool AllowNewRuleset, long[] EditableRulesetIds,
    bool AllowRequirePullRequest, bool AllowBlockForcePush, int MaxWrites, int MaxCandidates, int MaxSeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? AllowedPullRequestApprovals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowLowerPullRequestApprovals = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowRemovePullRequest = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowRemoveForcePushBlock = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long[]? RemovableBypassTeamIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowLowerToSelectedThresholds = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowBlockDeletion = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PolicyRepairScope? PolicyPlan = null)
{
    // Existing operation codes keep their original meaning in saved objectives and results.
    private static readonly string[] MergeCodes = ["PullRequestUnapproved", "PullRequestApproved",
        .. Enumerable.Range(2, 9).Select(n => "PullRequestApproved" + n.ToString(System.Globalization.CultureInfo.InvariantCulture))];
    public static IReadOnlyList<string> MergeOperations { get; } = Array.AsReadOnly(MergeCodes);
    public static int ReviewCount(string operation) => Array.IndexOf(MergeCodes, operation);
    private static int OperationRank(string operation) => operation switch
    {
        "ForcePush" => -2, "FastForward" => -1, _ => ReviewCount(operation)
    };

    private static readonly JsonSerializerOptions InputOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    public static RepairObjectives? Parse(string json)
    {
        try
        {
            var value = JsonSerializer.Deserialize<RepairObjectives>(json, InputOptions);
            if (value?.PolicyPlan is { } scope)
                return value is { Goals.Length: 0, EditableRulesetIds.Length: 0, AllowNewRuleset: false,
                    AllowRequirePullRequest: false, AllowBlockForcePush: false, AllowBlockDeletion: false,
                    AllowLowerPullRequestApprovals: false, AllowRemovePullRequest: false, AllowRemoveForcePushBlock: false,
                    AllowLowerToSelectedThresholds: false, AllowedPullRequestApprovals: null, RemovableBypassTeamIds: null,
                    MaxWrites: 0, MaxCandidates: 0, MaxSeconds: 0 }
                    && scope.Baseline != Guid.Empty && scope.Choices is { Length: > 0 } && scope.Sources is not null
                    && scope.Choices.All(c => c is not null && c.JobId != Guid.Empty)
                    && scope.Choices.DistinctBy(c => c.JobId).Count() == scope.Choices.Length ? value : null;
            if (value is not { Goals.Length: > 0, EditableRulesetIds: not null, MaxWrites: >= 0, MaxCandidates: > 0, MaxSeconds: > 0 }
                || value.EditableRulesetIds.Any(id => id <= 0)
                || value.AllowedPullRequestApprovals is { } counts &&
                    (counts.Any(count => count is < 0 or > 10) || counts.Length > 0 && !value.AllowRequirePullRequest)
                || value.AllowLowerPullRequestApprovals && value.AllowedPullRequestApprovals?.Contains(0) != true
                || value.AllowLowerToSelectedThresholds && value.AllowedPullRequestApprovals is not { Length: > 0 }
                || value.RemovableBypassTeamIds?.Any(id => id <= 0) == true
                || value.Goals.Any(goal => goal is null || goal.UserId <= 0 || string.IsNullOrWhiteSpace(goal.Login)
                    || !goal.Login.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')
                    || goal.Operation is not ("FastForward" or "ForcePush" or "DeleteBranch") && ReviewCount(goal.Operation) < 0)
                || value.Goals.GroupBy(goal => goal.UserId).Any(group => group.Select(goal => goal.Login).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any()))
                return null;
            return value;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [JsonIgnore]
    public bool HasConflictingGoals => FindConflict() is not null;

    public (RepairGoal Allow, RepairGoal Deny)? FindConflict()
    {
        foreach (var actor in Goals.GroupBy(goal => goal.UserId))
        {
            // Deleting an existing ref is independent of updating or merging it.
            var deletion = actor.FirstOrDefault(goal => goal.Operation == "DeleteBranch" && goal.Allow);
            if (deletion is not null && actor.FirstOrDefault(goal => goal.Operation == "DeleteBranch" && !goal.Allow) is { } denied)
                return (deletion, denied);
            var updates = actor.Where(goal => goal.Operation != "DeleteBranch").ToArray();
            if (updates.Where(goal => goal.Allow).MinBy(goal => OperationRank(goal.Operation)) is { } allowed
                && updates.FirstOrDefault(goal => !goal.Allow && OperationRank(goal.Operation) >= OperationRank(allowed.Operation)) is { } blocked)
                return (allowed, blocked);
        }
        return null;
    }
}

public sealed record RepairObjectiveVersion(Guid Id, int Revision, Guid ApprovedBy, RepairObjectives Specification);
public sealed record RepairPlanDetails(Guid BaselineJobId, Guid ObjectiveVersionId, string Status, string? Reason, JsonElement? Result);
public sealed record RepairPlanSummary(Guid Id, int ObjectiveRevision, string Status);
public sealed record RepairBranchPolicy(bool PullRequest = false, int Reviews = 0, bool ForceBlock = false);
public sealed record RepairBasis(string CheckId, string Verdict, JsonElement? Observed, JsonElement Expected, RepairBranchPolicy? Policy = null)
{
    public static IReadOnlyList<string> SupportedChecks { get; } = Array.AsReadOnly<string>(["SC-01", "SC-02", "SC-03", "SC-04", "SC-10"]);
}

public sealed partial class RepairPlanStore(NpgsqlDataSource tenant)
{
    public async Task<IReadOnlyList<RepairPlanSummary>> ReadListAsync(Guid baseline, CancellationToken token)
    {
        await using var cmd = tenant.CreateCommand("""
            SELECT p.job_id, v.revision, j.status FROM repair_plan p JOIN work_job j ON j.job_id = p.job_id
            JOIN repair_objective_version v USING (objective_version_id)
            JOIN assessment a ON a.assessment_id = p.baseline_assessment_id
            WHERE a.job_id = @baseline ORDER BY j.accepted_at DESC, j.job_id
            """);
        cmd.Parameters.AddWithValue("baseline", baseline);
        var rows = new List<RepairPlanSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2)));
        return rows;
    }

    public async Task<IReadOnlyList<RepairObjectiveVersion>> ReadObjectivesAsync(Guid baseline, CancellationToken token)
    {
        var versions = new List<RepairObjectiveVersion>();
        await using var cmd = tenant.CreateCommand("""
            SELECT v.objective_version_id, v.revision, v.approved_by, v.specification
            FROM assessment a JOIN repair_objective_version v
                ON to_jsonb(v.repository_id) = a.effective_scope -> 'repositoryId' AND v.branch = a.effective_scope ->> 'branch'
            WHERE a.job_id = @baseline ORDER BY v.revision DESC
            """);
        cmd.Parameters.AddWithValue("baseline", baseline);
        await using var rows = await cmd.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (RepairObjectives.Parse(rows.GetString(3)) is { } specification)
                versions.Add(new(rows.GetGuid(0), rows.GetInt32(1), rows.GetGuid(2), specification));
        }
        return versions;
    }

    public async Task<bool> ApproveObjectivesAsync(Guid baseline, Guid approvedBy, int previousRevision,
        RepairObjectives value, CancellationToken token)
    {
        return value.PolicyPlan is null
            ? await SaveObjectivesAsync(baseline, approvedBy, previousRevision, value, token)
            : await ApprovePolicyObjectivesAsync(baseline, approvedBy, previousRevision, _ => value, token) == true;
    }

    // Bind, validate and freeze the choices against the same server-side evidence snapshot.
    public async Task<bool?> ApprovePolicyObjectivesAsync(Guid baseline, Guid approvedBy, int previousRevision,
        Func<IReadOnlyList<ReportItem>, RepairObjectives?> bind, CancellationToken token)
    {
        var sources = await ReadPolicySourcesAsync(baseline, token);
        var value = bind(Array.AsReadOnly(sources));
        if (value is null) return null;
        if (value.PolicyPlan is not { } request || request.Baseline != baseline || !PolicyInputsValid(request, sources))
            return false;
        return await SaveObjectivesAsync(baseline, approvedBy, previousRevision,
            value with { PolicyPlan = request with { Sources = sources } }, token);
    }

    private async Task<bool> SaveObjectivesAsync(Guid baseline, Guid approvedBy, int previousRevision,
        RepairObjectives value, CancellationToken token)
    {
        if (previousRevision < 0 || previousRevision == int.MaxValue || value.HasConflictingGoals) return false;
        await using var cmd = tenant.CreateCommand("""
            INSERT INTO repair_objective_version (repository_id, branch, revision, approved_by, specification)
            SELECT (a.effective_scope ->> 'repositoryId')::bigint, a.effective_scope ->> 'branch', @previous + 1,
                @account, @specification
            FROM assessment a
            WHERE a.job_id = @baseline AND @previous = coalesce((SELECT max(v.revision) FROM repair_objective_version v
               WHERE to_jsonb(v.repository_id) = a.effective_scope -> 'repositoryId' AND v.branch = a.effective_scope ->> 'branch'), 0)
            ON CONFLICT DO NOTHING
            """);
        cmd.Parameters.AddWithValue("baseline", baseline);
        cmd.Parameters.AddWithValue("account", approvedBy);
        cmd.Parameters.AddWithValue("previous", previousRevision);
        cmd.Parameters.AddWithValue("specification", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<RepairPlanDetails?> ReadAsync(Guid job, CancellationToken token)
    {
        await using var cmd = tenant.CreateCommand("""
            SELECT a.job_id, p.objective_version_id, j.status, j.reason_code, p.result FROM repair_plan p
            JOIN assessment a ON a.assessment_id = p.baseline_assessment_id JOIN work_job j ON j.job_id = p.job_id
            WHERE j.job_id = @job
            """);
        cmd.Parameters.AddWithValue("job", job);
        await using var row = await cmd.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(row.GetGuid(0), row.GetGuid(1), row.GetString(2),
            row.IsDBNull(3) ? null : row.GetString(3), row.IsDBNull(4) ? null : row.GetFieldValue<JsonElement>(4)) : null;
    }

    public async Task<RepairObjectives?> ReadPlanObjectivesAsync(Guid plan, CancellationToken token)
    {
        await using var cmd = tenant.CreateCommand("""
            SELECT v.specification FROM repair_plan p JOIN repair_objective_version v USING (objective_version_id)
            WHERE p.job_id = @job
            """);
        cmd.Parameters.AddWithValue("job", plan);
        return await cmd.ExecuteScalarAsync(token) is string specification ? RepairObjectives.Parse(specification) : null;
    }

    public async Task<RepairBasis?> ReadBasisAsync(Guid plan, CancellationToken token)
    {
        await using var cmd = tenant.CreateCommand("""
            SELECT b.check_code, b.verdict, b.observed, b.expected, j.input_snapshot -> 'branchPolicy'
            FROM read_repair_basis(@job) b JOIN work_job j ON j.job_id = @job
            """);
        cmd.Parameters.AddWithValue("job", plan);
        await using var row = await cmd.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(row.GetString(0), row.GetString(1),
            row.IsDBNull(2) ? null : row.GetFieldValue<JsonElement>(2), row.GetFieldValue<JsonElement>(3),
            row.IsDBNull(4) ? null : row.GetFieldValue<JsonElement>(4).Deserialize<RepairBranchPolicy>(JsonSerializerOptions.Web)) : null;
    }

    public async Task<JsonElement?> ReadExpectedGoalsAsync(Guid plan, CancellationToken token)
    {
        await using var cmd = tenant.CreateCommand("SELECT result -> 'after' FROM repair_plan WHERE job_id = @job");
        cmd.Parameters.AddWithValue("job", plan);
        return await cmd.ExecuteScalarAsync(token) is string json
            ? JsonSerializer.Deserialize<JsonElement>(json) : null;
    }

    public async Task<bool> PublishAsync(AssessmentJobLease lease, JsonElement result, CancellationToken token)
    {
        await using var cmd = tenant.CreateCommand("SELECT publish_repair_plan(@job_id, @attempt_no, @result)");
        Sc02AssessmentLeaseStore.AddAttemptParameters(cmd, lease);
        cmd.Parameters.AddWithValue("result", NpgsqlDbType.Jsonb, result.GetRawText());
        return await cmd.ExecuteScalarAsync(token) is true;
    }
}
