using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed record GitHubLinkAttempt(Guid Id, Guid OrganizationId, Guid AccountId, DateTime ExpiresAt, JsonElement? Proof);
public sealed record GitHubLink(Guid OrganizationId, Guid ConnectionId, long OwnerId, string Status);

public sealed class GitHubLinkStore(NpgsqlDataSource management)
{
    public async Task<Guid?> BeginAsync(Guid organization, Guid account, CancellationToken token)
    {
        await using var command = management.CreateCommand("""
            INSERT INTO github_link_attempt (organization_id, account_id)
            SELECT @org, @account FROM membership WHERE organization_id = @org AND account_id = @account
              AND role = 'Admin' AND status = 'Active' RETURNING attempt_id
            """);
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("account", account);
        return await command.ExecuteScalarAsync(token) as Guid?;
    }

    public async Task<GitHubLinkAttempt?> ReadAttemptAsync(Guid attempt, Guid organization, Guid account, CancellationToken token)
    {
        await using var command = management.CreateCommand("""
            SELECT expires_at, proof FROM github_link_attempt WHERE attempt_id = @attempt AND organization_id = @org
              AND account_id = @account AND expires_at > clock_timestamp()
            """);
        command.Parameters.AddWithValue("attempt", attempt);
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("account", account);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(attempt, organization, account, row.GetDateTime(0),
            row.IsDBNull(1) ? null : row.GetFieldValue<JsonElement>(1)) : null;
    }

    public async Task<bool> CompleteAttemptAsync(Guid attempt, Guid organization, Guid account, JsonElement proof, CancellationToken token)
    {
        await using var command = management.CreateCommand("""
            UPDATE github_link_attempt SET proof = @proof WHERE attempt_id = @attempt AND organization_id = @org
              AND account_id = @account AND expires_at > clock_timestamp() AND proof IS NULL
              AND EXISTS (SELECT FROM membership WHERE organization_id = @org AND account_id = @account
                  AND role = 'Admin' AND status = 'Active')
            """);
        command.Parameters.AddWithValue("attempt", attempt);
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("proof", NpgsqlDbType.Jsonb, proof.GetRawText());
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<string?> ReserveAsync(GitHubLinkAttempt attempt, long owner, CancellationToken token)
    {
        await using var connection = await management.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await OrganizationStore.LockOrganizationAsync(connection, transaction, attempt.OrganizationId, token)
            || !await OrganizationStore.IsAdminAsync(connection, transaction, attempt.OrganizationId, attempt.AccountId, token))
            return null;
        await using var insert = new NpgsqlCommand("""
            INSERT INTO github_link_registry (github_organization_id, organization_id, connection_id, status, reservation_expires_at)
            SELECT @owner, @org, @id, 'Reserved', expires_at FROM github_link_attempt
            WHERE attempt_id = @id AND organization_id = @org AND account_id = @actor AND proof IS NOT NULL
              AND expires_at > clock_timestamp()
            ON CONFLICT DO NOTHING
            """, connection, transaction);
        LinkParameters(insert, attempt.OrganizationId, attempt.Id, owner);
        insert.Parameters.AddWithValue("actor", attempt.AccountId);
        await insert.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return (await ReadLinkAsync(attempt.OrganizationId, attempt.Id, token)) is { } link && link.OwnerId == owner ? link.Status : null;
    }

    public async Task<bool> MayWriteReservedAsync(GitHubLinkAttempt attempt, long owner, CancellationToken token)
    {
        await using var command = management.CreateCommand("""
            SELECT 1 FROM github_link_registry r JOIN github_link_attempt a ON r.connection_id = a.attempt_id
            JOIN membership m ON m.organization_id = r.organization_id AND m.account_id = a.account_id
            WHERE r.organization_id = @org AND r.connection_id = @id AND r.github_organization_id = @owner
              AND r.status = 'Reserved' AND r.reservation_expires_at > clock_timestamp()
              AND a.account_id = @actor AND a.organization_id = @org AND a.proof IS NOT NULL
              AND a.expires_at > clock_timestamp() AND m.role = 'Admin' AND m.status = 'Active'
            """);
        LinkParameters(command, attempt.OrganizationId, attempt.Id, owner);
        command.Parameters.AddWithValue("actor", attempt.AccountId);
        return await command.ExecuteScalarAsync(token) is int;
    }

    public async Task<bool> MayUpdateAsync(GitHubLink link, Guid actor, CancellationToken token, Guid? proofAttempt = null)
    {
        await using var command = management.CreateCommand("""
            SELECT 1 FROM github_link_registry r JOIN membership m ON r.organization_id = m.organization_id
            WHERE r.organization_id = @org AND r.connection_id = @id AND r.github_organization_id = @owner
              AND r.status = 'Active' AND m.account_id = @actor AND m.role = 'Admin' AND m.status = 'Active'
              AND (@proof IS NULL OR EXISTS (SELECT FROM github_link_attempt a WHERE a.attempt_id = @proof
                  AND a.organization_id = @org AND a.account_id = @actor AND a.proof IS NOT NULL AND a.expires_at > clock_timestamp()))
            """);
        LinkParameters(command, link.OrganizationId, link.ConnectionId, link.OwnerId);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("proof", NpgsqlDbType.Uuid, (object?)proofAttempt ?? DBNull.Value);
        return await command.ExecuteScalarAsync(token) is int;
    }

    public async Task<GitHubLink?> FindActiveOwnerAsync(Guid organization, long owner, CancellationToken token)
    {
        await using var command = management.CreateCommand("""
            SELECT connection_id FROM github_link_registry
            WHERE organization_id = @org AND github_organization_id = @owner AND status = 'Active'
            """);
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) is Guid id ? new(organization, id, owner, "Active") : null;
    }

    public async Task<bool> ActivateAsync(GitHubLinkAttempt attempt, long owner, CancellationToken token)
    {
        await using var connection = await management.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE github_link_registry SET status = 'Active', reservation_expires_at = NULL
            WHERE organization_id = @org AND connection_id = @id AND github_organization_id = @owner AND status = 'Reserved'
            """, connection, transaction);
        LinkParameters(command, attempt.OrganizationId, attempt.Id, owner);
        if (await command.ExecuteNonQueryAsync(token) == 1)
            await OrganizationStore.AuditAsync(connection, transaction, attempt.OrganizationId, attempt.AccountId,
                "connect_github", "github_connection", attempt.Id, token);
        await transaction.CommitAsync(token);
        return (await ReadLinkAsync(attempt.OrganizationId, attempt.Id, token)) is { Status: "Active", OwnerId: var id } && id == owner;
    }

    public async Task<GitHubLink?> ReadLinkAsync(Guid organization, Guid id, CancellationToken token)
    {
        await using var command = management.CreateCommand("""
            SELECT github_organization_id, status FROM github_link_registry WHERE organization_id = @org AND connection_id = @id
            """);
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("id", id);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(organization, id, row.GetInt64(0), row.GetString(1)) : null;
    }

    public async Task<bool> StartDisconnectAsync(GitHubLink link, Guid actor, CancellationToken token)
    {
        await using var connection = await management.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await OrganizationStore.LockOrganizationAsync(connection, transaction, link.OrganizationId, token)
            || !await OrganizationStore.IsAdminAsync(connection, transaction, link.OrganizationId, actor, token))
            return false;
        await using var command = new NpgsqlCommand("""
            UPDATE github_link_registry SET status = 'Disconnecting'
            WHERE organization_id = @org AND connection_id = @id AND github_organization_id = @owner AND status = 'Active'
            """, connection, transaction);
        LinkParameters(command, link.OrganizationId, link.ConnectionId, link.OwnerId);
        if (await command.ExecuteNonQueryAsync(token) == 1)
            await OrganizationStore.AuditAsync(connection, transaction, link.OrganizationId, actor,
                "disconnect_github", "github_connection", link.ConnectionId, token);
        await transaction.CommitAsync(token);
        return (await ReadLinkAsync(link.OrganizationId, link.ConnectionId, token))?.Status == "Disconnecting";
    }

    public async Task<GitHubLink?> FindSettlementAsync(Guid organization, CancellationToken token)
    {
        await using var command = management.CreateCommand("""
            SELECT connection_id, github_organization_id, status FROM github_link_registry WHERE organization_id = @org
              AND (status = 'Disconnecting' OR status = 'Reserved' AND reservation_expires_at <= clock_timestamp())
            ORDER BY reservation_expires_at, connection_id LIMIT 1
            """);
        command.Parameters.AddWithValue("org", organization);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(organization, row.GetGuid(0), row.GetInt64(1), row.GetString(2)) : null;
    }

    public async Task<bool> SettleAsync(GitHubLink link, bool saved, CancellationToken token)
    {
        await using var command = management.CreateCommand("SELECT settle_github_link(@org, @id, @owner, @status, @saved)");
        LinkParameters(command, link.OrganizationId, link.ConnectionId, link.OwnerId);
        command.Parameters.AddWithValue("status", link.Status);
        command.Parameters.AddWithValue("saved", saved);
        return await command.ExecuteScalarAsync(token) is true;
    }

    private static void LinkParameters(NpgsqlCommand command, Guid organization, Guid connection, long owner)
    {
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("id", connection);
        command.Parameters.AddWithValue("owner", owner);
    }
}
