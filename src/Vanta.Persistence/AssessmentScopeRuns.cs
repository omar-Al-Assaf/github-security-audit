namespace Vanta.Persistence;

public sealed record ScopeRunJob(Guid JobId, long RepositoryId, string CheckId, string Status);
public sealed record ScopeRun(string ScopeName, long ScopeRevision, Guid PolicyVersionId, string? PolicyName, int PolicyNumber,
    IReadOnlyList<ScopeRunJob> Jobs);

public sealed partial class Sc02AssessmentJobStore
{
    public async Task<ScopeRun?> ReadScopeRunAsync(Guid id, CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT root.input_snapshot ->> 'scopeName', (root.input_snapshot ->> 'scopeRevision')::bigint,
                root.policy_version_id, p.name, p.version_number, j.job_id,
                (j.input_snapshot #>> '{target,repositoryId}')::bigint, j.input_snapshot #>> '{target,checkId}', j.status
            FROM work_job root JOIN policy_version p ON p.policy_version_id = root.policy_version_id
            JOIN work_job j ON j.scope_run_id = root.job_id
            WHERE root.job_id = @id AND root.scope_run_id = root.job_id
            ORDER BY 7, 8
            """);
        query.Parameters.AddWithValue("id", id);
        await using var row = await query.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
            return null;
        var jobs = new List<ScopeRunJob>();
        var result = new ScopeRun(row.GetString(0), row.GetInt64(1), row.GetGuid(2),
            row.IsDBNull(3) ? null : row.GetString(3), row.GetInt32(4), jobs);
        do
            jobs.Add(new(row.GetGuid(5), row.GetInt64(6), row.GetString(7), row.GetString(8)));
        while (await row.ReadAsync(token));
        return result;
    }

    public async Task<IReadOnlyList<(Guid Id, DateTime AcceptedAt)>> ReadRecentScopeRunsAsync(Guid scopeId, CancellationToken token)
    {
        await using var query = tenant.CreateCommand("""
            SELECT job_id, accepted_at FROM work_job
            WHERE scope_id = @scope AND scope_run_id = job_id
            ORDER BY accepted_at DESC, job_id DESC LIMIT 20
            """);
        query.Parameters.AddWithValue("scope", scopeId);
        await using var rows = await query.ExecuteReaderAsync(token);
        var runs = new List<(Guid, DateTime)>();
        while (await rows.ReadAsync(token))
            runs.Add((rows.GetGuid(0), rows.GetDateTime(1)));
        return runs;
    }
}
