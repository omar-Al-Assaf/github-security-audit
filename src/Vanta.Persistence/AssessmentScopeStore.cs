using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record AssessmentScopeSelection(long[] RepositoryIds, string[] CheckIds)
{
    public const int MaximumRepositories = 500;
    public static IReadOnlyList<string> SupportedChecks { get; } =
        Array.AsReadOnly(Enumerable.Range(1, 24).Select(number => FormattableString.Invariant($"SC-{number:00}")).ToArray());

    public bool IsValid => RepositoryIds is { Length: > 0 and <= MaximumRepositories }
        && RepositoryIds.All(id => id > 0) && RepositoryIds.Distinct().Count() == RepositoryIds.Length
        && CheckIds is { Length: > 0 } && CheckIds.All(SupportedChecks.Contains)
        && CheckIds.Distinct(StringComparer.Ordinal).Count() == CheckIds.Length;

    internal static AssessmentScopeSelection? Read(JsonElement selection)
    {
        if (selection.TryGetProperty("branchMode", out var branch) && branch.ValueKind == JsonValueKind.String
            && branch.GetString() == "Default" && selection.TryGetProperty("repositoryIds", out _)
            && selection.Deserialize<AssessmentScopeSelection>(JsonSerializerOptions.Web) is { IsValid: true } chosen)
            return chosen;
        return null;
    }

    internal string Serialize() => JsonSerializer.Serialize(new { BranchMode = "Default", RepositoryIds, CheckIds }, JsonSerializerOptions.Web);
}

public sealed record AssessmentScope(Guid Id, long Revision, string Name, Guid ConnectionId, Guid PolicyVersionId,
    string? PolicyName, int PolicyNumber, AssessmentScopeSelection Selection);

public sealed record ScopeConnection(Guid Id, long OwnerId, long InstallationId, long[] RepositoryIds,
    string? OwnerLogin, DateTime? VerifiedAt, ConnectionRepository[] Inventory);
public sealed record ScopeCoverage(string Check, int Complete, int Incomplete, int NotApplicable, DateTime? ObservedAt);

public sealed class AssessmentScopeStore(NpgsqlDataSource tenant)
{
    private const string Projection = """
        SELECT s.scope_id, s.revision, s.name, s.connection_id, s.policy_version_id, p.name, p.version_number, s.selection
        FROM assessment_scope s JOIN policy_version p ON p.policy_version_id = s.policy_version_id
        """;

    public async Task<IReadOnlyList<AssessmentScope>> ListAsync(CancellationToken token)
    {
        await using var query = tenant.CreateCommand(Projection + " ORDER BY s.name, s.scope_id");
        await using var rows = await query.ExecuteReaderAsync(token);
        var scopes = new List<AssessmentScope>();
        while (await rows.ReadAsync(token))
            if (ReadScope(rows) is { } scope)
                scopes.Add(scope);
        return scopes;
    }

    public async Task<AssessmentScope?> ReadAsync(Guid id, CancellationToken token)
    {
        await using var query = tenant.CreateCommand(Projection + " WHERE s.scope_id = @scope");
        query.Parameters.AddWithValue("scope", id);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadScope(row) : null;
    }

    public async Task<IReadOnlyList<ScopeConnection>> ListActiveConnectionsAsync(CancellationToken token, Guid? connectionId = null)
    {
        var filter = connectionId.HasValue ? " AND connection_id = @id" : "";
        await using var query = tenant.CreateCommand($"""
            SELECT connection_id, github_organization_id, installation_id, repository_access, owner_login, verified_at, repository_inventory
            FROM github_connection WHERE status = 'Active'{filter}
            ORDER BY github_organization_id, connection_id
            """);
        if (connectionId is { } id) query.Parameters.AddWithValue("id", id);
        await using var rows = await query.ExecuteReaderAsync(token);
        var connections = new List<ScopeConnection>();
        while (await rows.ReadAsync(token))
        {
            try
            {
                if (rows.GetFieldValue<JsonElement>(3).Deserialize<long[]>() is { } ids && ids.All(id => id > 0))
                    connections.Add(new(rows.GetGuid(0), rows.GetInt64(1), rows.GetInt64(2), ids.Distinct().Order().ToArray(),
                        rows.IsDBNull(4) ? null : rows.GetString(4), rows.IsDBNull(5) ? null : rows.GetDateTime(5),
                        rows.IsDBNull(6) ? [] : rows.GetFieldValue<JsonElement>(6).Deserialize<ConnectionRepository[]>(JsonSerializerOptions.Web) ?? []));
            }
            catch (JsonException)
            {
                // An unreadable authorized repository list cannot be offered for selection.
            }
        }
        return connections;
    }

    public static bool PolicySupports(PolicyVersion version, string check) =>
        Sc02AssessmentJobStore.SupportsScopeCheck(version.Requirements, check);

    public async Task<IReadOnlyList<ScopeCoverage>> ReadCoverageAsync(AssessmentScope scope, ScopeConnection connection,
        CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            WITH latest AS (
                SELECT DISTINCT ON (j.input_snapshot #>> '{target,repositoryId}', j.input_snapshot #>> '{target,checkId}')
                    j.input_snapshot #>> '{target,checkId}' AS check_code, j.status, j.finished_at, r.verdict
                FROM work_job j LEFT JOIN assessment a ON a.job_id = j.job_id
                LEFT JOIN check_result r USING (assessment_id)
                WHERE j.kind = 'Assessment' AND j.connection_id = @connection AND j.policy_version_id = @policy
                    AND j.input_snapshot -> 'installationId' = to_jsonb(@installation)
                    AND j.input_snapshot #>> '{target,repositoryId}' = ANY(@repositories)
                    AND j.input_snapshot #>> '{target,checkId}' = ANY(@checks)
                    AND j.status IN ('Completed', 'Partial', 'Failed')
                ORDER BY j.input_snapshot #>> '{target,repositoryId}', j.input_snapshot #>> '{target,checkId}',
                    j.finished_at DESC, j.job_id DESC
            )
            SELECT check_code,
                count(*) FILTER (WHERE status = 'Completed' AND verdict IN ('Satisfied', 'Violated'))::integer,
                count(*) FILTER (WHERE status <> 'Completed' OR verdict IS NULL OR verdict = 'Inconclusive')::integer,
                count(*) FILTER (WHERE status = 'Completed' AND verdict = 'NotApplicable')::integer,
                max(finished_at)
            FROM latest GROUP BY check_code ORDER BY check_code
            """);
        query.Parameters.AddWithValue("connection", connection.Id);
        query.Parameters.AddWithValue("policy", scope.PolicyVersionId);
        query.Parameters.AddWithValue("installation", connection.InstallationId);
        query.Parameters.AddWithValue("repositories", scope.Selection.RepositoryIds.Select(id =>
            id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray());
        query.Parameters.AddWithValue("checks", scope.Selection.CheckIds);
        var readings = new List<ScopeCoverage>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            readings.Add(new(rows.GetString(0), rows.GetInt32(1), rows.GetInt32(2), rows.GetInt32(3),
                rows.IsDBNull(4) ? null : rows.GetDateTime(4)));
        return readings;
    }

    public async Task<long?> SaveAsync(Guid id, long revision, ScopeConnection authorizedConnection, Guid policyId,
        string name, AssessmentScopeSelection selection, Guid actor, CancellationToken token)
    {
        if (!selection.IsValid)
            return null;
        await using var command = tenant.CreateCommand("SELECT save_assessment_scope(@scope, @revision, @connection, @owner, @policy, @name, @selection, @actor)");
        command.Parameters.AddWithValue("scope", id);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("connection", authorizedConnection.Id);
        command.Parameters.AddWithValue("owner", authorizedConnection.OwnerId);
        command.Parameters.AddWithValue("policy", policyId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("selection", NpgsqlDbType.Jsonb, selection.Serialize());
        command.Parameters.AddWithValue("actor", actor);
        return await command.ExecuteScalarAsync(token) is long saved ? saved : null;
    }

    private static AssessmentScope? ReadScope(NpgsqlDataReader row)
    {
        var selection = row.GetFieldValue<JsonElement>(7);
        try
        {
            var chosen = AssessmentScopeSelection.Read(selection);
            if (chosen is null && selection.TryGetProperty("repositoryId", out var repository)
                && repository.ValueKind == JsonValueKind.Number && repository.TryGetInt64(out var id)
                && selection.TryGetProperty("checkId", out var check) && check.ValueKind == JsonValueKind.String)
                chosen = new([id], [check.GetString()!]);
            return chosen is { IsValid: true }
                ? new(row.GetGuid(0), row.GetInt64(1), row.GetString(2), row.GetGuid(3), row.GetGuid(4),
                    row.IsDBNull(5) ? null : row.GetString(5), row.GetInt32(6), chosen)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
