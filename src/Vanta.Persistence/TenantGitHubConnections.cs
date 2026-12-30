using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record ConnectionRepository(long Id, string Name, string? DefaultBranch);
public sealed record TenantGitHubConnection(Guid Id, long OwnerId, long InstallationId, string Status, string? OwnerLogin,
    DateTime? VerifiedAt, long Revision, long[] RepositoryIds, ConnectionRepository[] Repositories);

public sealed class TenantGitHubConnections(NpgsqlDataSource tenant, GitHubLinkStore links)
{
    private const string ConnectionProjection = """
        SELECT connection_id, github_organization_id, installation_id, status, owner_login, verified_at, revision,
            repository_access, repository_inventory FROM github_connection
        """;

    public async Task<IReadOnlyList<TenantGitHubConnection>> ListAsync(CancellationToken token)
    {
        var records = new List<TenantGitHubConnection>();
        await using var command = tenant.CreateCommand(ConnectionProjection + " ORDER BY github_organization_id, connection_id");
        await using var row = await command.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token))
            records.Add(Read(row));
        return records;
    }

    public async Task<TenantGitHubConnection?> ReadAsync(Guid id, CancellationToken token)
    {
        await using var command = tenant.CreateCommand(ConnectionProjection + " WHERE connection_id = @id");
        command.Parameters.AddWithValue("id", id);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? Read(row) : null;
    }

    public async Task<bool> SaveLinkAsync(GitHubLinkAttempt attempt, long owner, long installation, string ownerLogin,
        DateTime checkedAt, long[] selection, ConnectionRepository[] repositories, CancellationToken token)
    {
        if (!ValidSelection(selection, repositories))
            return false;
        var state = await links.ReserveAsync(attempt, owner, token);
        if (state == "Active")
            return (await ReadAsync(attempt.Id, token)) is { Status: "Active" } existing
                && existing.OwnerId == owner && existing.InstallationId == installation && existing.RepositoryIds.SequenceEqual(selection);
        if (state != "Reserved")
            return false;

        await using var connection = await tenant.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, attempt.Id, token);
        if (!await links.MayWriteReservedAsync(attempt, owner, token))
            return (await links.ReadLinkAsync(attempt.OrganizationId, attempt.Id, token)) is { Status: "Active", OwnerId: var active }
                && active == owner && await HasLocalLinkAsync(connection, transaction, attempt.Id, owner, installation, token, selection);
        await using var save = new NpgsqlCommand("""
            INSERT INTO github_connection (connection_id, github_organization_id, installation_id, status, repository_access,
                owner_login, verified_at, repository_inventory)
            VALUES (@id, @owner, @installation, 'Active', to_jsonb(@selection), @login, @checked, @inventory)
            ON CONFLICT (connection_id) DO NOTHING
            """, connection, transaction);
        save.Parameters.AddWithValue("id", attempt.Id);
        save.Parameters.AddWithValue("owner", owner);
        save.Parameters.AddWithValue("installation", installation);
        AddInventory(save, ownerLogin, checkedAt, selection, repositories);
        if (await save.ExecuteNonQueryAsync(token) == 0
            && !await HasLocalLinkAsync(connection, transaction, attempt.Id, owner, installation, token, selection))
            return false;
        await transaction.CommitAsync(token);
        return await links.ActivateAsync(attempt, owner, token);
    }

    public async Task<bool> SaveInventoryAsync(GitHubLink link, Guid actor, long revision, string ownerLogin, DateTime verifiedAt,
        long[] selection, ConnectionRepository[] repositories, CancellationToken token,
        long? replacementInstallation = null, Guid? proofAttempt = null)
    {
        if (replacementInstallation.HasValue != proofAttempt.HasValue || !ValidSelection(selection, repositories, allowEmpty: true))
            return false;
        await using var connection = await tenant.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, link.ConnectionId, token);
        if (!await links.MayUpdateAsync(link, actor, token, proofAttempt))
            return false;
        if (replacementInstallation is { } installation)
        {
            await using var replace = new NpgsqlCommand("SELECT replace_github_installation(@id, @owner, @revision, @installation)", connection, transaction);
            replace.Parameters.AddWithValue("id", link.ConnectionId);
            replace.Parameters.AddWithValue("owner", link.OwnerId);
            replace.Parameters.AddWithValue("revision", revision);
            replace.Parameters.AddWithValue("installation", installation);
            if (await replace.ExecuteScalarAsync(token) is not true)
                return false;
        }
        await using var update = new NpgsqlCommand("""
            UPDATE github_connection SET repository_access = to_jsonb(@selection), owner_login = @login, verified_at = @checked,
                repository_inventory = @inventory, revision = revision + 1
            WHERE connection_id = @id AND github_organization_id = @owner AND status = 'Active' AND revision = @revision
            """, connection, transaction);
        update.Parameters.AddWithValue("id", link.ConnectionId);
        update.Parameters.AddWithValue("owner", link.OwnerId);
        update.Parameters.AddWithValue("revision", revision);
        AddInventory(update, ownerLogin, verifiedAt, selection, repositories);
        if (await update.ExecuteNonQueryAsync(token) != 1)
            return false;
        await using var revoke = new NpgsqlCommand("SELECT cancel_jobs_outside_github_scope(@id, @owner, @actor)", connection, transaction);
        revoke.Parameters.AddWithValue("id", link.ConnectionId);
        revoke.Parameters.AddWithValue("owner", link.OwnerId);
        revoke.Parameters.AddWithValue("actor", actor);
        await revoke.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }

    public async Task<bool> SettleAsync(GitHubLink link, CancellationToken token)
    {
        await using var connection = await tenant.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, link.ConnectionId, token);
        if (await links.ReadLinkAsync(link.OrganizationId, link.ConnectionId, token) != link)
            return false;
        bool saved;
        if (link.Status == "Reserved")
            saved = await HasLocalLinkAsync(connection, transaction, link.ConnectionId, link.OwnerId, null, token);
        else if (link.Status == "Disconnecting")
        {
            await using var disable = new NpgsqlCommand("SELECT disable_github_connection(@id, @owner)", connection, transaction);
            disable.Parameters.AddWithValue("id", link.ConnectionId);
            disable.Parameters.AddWithValue("owner", link.OwnerId);
            saved = await disable.ExecuteScalarAsync(token) is true;
            if (!saved)
                return false;
            await transaction.CommitAsync(token);
        }
        else
            return false;
        return await links.SettleAsync(link, saved, token);
    }

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", "vanta:connection:" + id.ToString("D"));
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<bool> HasLocalLinkAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, long owner,
        long? installation, CancellationToken token, long[]? selection = null)
    {
        await using var query = new NpgsqlCommand("""
            SELECT 1 FROM github_connection WHERE connection_id = @id AND github_organization_id = @owner
              AND (@installation IS NULL OR installation_id = @installation) AND status = 'Active'
              AND (@selection IS NULL OR repository_access = to_jsonb(@selection))
            """, connection, transaction);
        query.Parameters.AddWithValue("id", id);
        query.Parameters.AddWithValue("owner", owner);
        query.Parameters.AddWithValue("installation", NpgsqlDbType.Bigint, (object?)installation ?? DBNull.Value);
        query.Parameters.AddWithValue("selection", NpgsqlDbType.Array | NpgsqlDbType.Bigint, (object?)selection ?? DBNull.Value);
        return await query.ExecuteScalarAsync(token) is int;
    }

    private static bool ValidSelection(long[] selection, ConnectionRepository[] repositories, bool allowEmpty = false) =>
        (allowEmpty || selection.Length > 0) && selection.Distinct().Count() == selection.Length
        && selection.All(repositories.Select(repository => repository.Id).ToHashSet().Contains);

    private static void AddInventory(NpgsqlCommand command, string login, DateTime verifiedAt, long[] selection, ConnectionRepository[] repositories)
    {
        command.Parameters.AddWithValue("login", login);
        command.Parameters.AddWithValue("checked", verifiedAt);
        command.Parameters.AddWithValue("selection", selection);
        command.Parameters.AddWithValue("inventory", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(repositories, JsonSerializerOptions.Web));
    }

    private static TenantGitHubConnection Read(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetInt64(1), row.GetInt64(2), row.GetString(3),
        row.IsDBNull(4) ? null : row.GetString(4), row.IsDBNull(5) ? null : row.GetDateTime(5), row.GetInt64(6),
        row.GetFieldValue<JsonElement>(7).Deserialize<long[]>() ?? [],
        row.IsDBNull(8) ? [] : row.GetFieldValue<JsonElement>(8).Deserialize<ConnectionRepository[]>(JsonSerializerOptions.Web) ?? []);
}
