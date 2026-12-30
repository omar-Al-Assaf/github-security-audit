using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record PolicyVersion(Guid Id, Guid PolicyId, int VersionNumber, string? Name, Guid? ApprovedBy,
    DateTime ApprovedAt, JsonElement Requirements);

public sealed class PolicyVersionStore(NpgsqlDataSource tenant)
{
    private const string Projection = """
        SELECT policy_version_id, policy_id, version_number, name, approved_by, approved_at, requirements
        FROM policy_version
        """;

    public async Task<IReadOnlyList<PolicyVersion>> ListAsync(CancellationToken token)
    {
        var versions = new List<PolicyVersion>();
        await using var query = tenant.CreateCommand(Projection + " ORDER BY approved_at DESC, version_number DESC, policy_version_id");
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            versions.Add(ReadVersion(rows));
        return versions;
    }

    public async Task<PolicyVersion?> ReadAsync(Guid versionId, CancellationToken token)
    {
        await using var query = tenant.CreateCommand(Projection + " WHERE policy_version_id = @id");
        query.Parameters.AddWithValue("id", versionId);
        await using var row = await query.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadVersion(row) : null;
    }

    public async Task<Guid?> ApproveAsync(Guid? previousVersionId, string name, Guid approvedBy,
        JsonElement requirements, CancellationToken token, Guid approvalId)
    {
        await using var command = tenant.CreateCommand("SELECT approve_policy_version(@id, @previous, @name, @approver, @requirements)");
        command.Parameters.AddWithValue("previous", NpgsqlDbType.Uuid, (object?)previousVersionId ?? DBNull.Value);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("approver", approvedBy);
        command.Parameters.AddWithValue("requirements", NpgsqlDbType.Jsonb, requirements.GetRawText());
        command.Parameters.AddWithValue("id", approvalId);
        return await command.ExecuteScalarAsync(token) is Guid id ? id : null;
    }

    private static PolicyVersion ReadVersion(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetGuid(1), row.GetInt32(2),
        row.IsDBNull(3) ? null : row.GetString(3), row.IsDBNull(4) ? null : row.GetGuid(4),
        row.GetDateTime(5), row.GetFieldValue<JsonElement>(6));
}
