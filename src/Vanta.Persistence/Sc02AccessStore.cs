using System.Collections.Concurrent;
using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence;

public sealed class TenantDatabaseUnavailableException(string message) : InvalidOperationException(message);

public sealed record Sc02Membership(AssessmentRequester Requester, string Role, string OrganizationName, string? DirectoryStatus)
{
    public bool CanRun => Role is "Admin" or "Evaluator";
}

public sealed record AssessmentDraft(Sc02AssessmentRequest Request, bool CanSubmit);

public sealed record AssessmentRevocation(Guid Id, Guid MembershipId, long Version);

public sealed class Sc02AccessStore(NpgsqlDataSource management)
{
    // Managed processors are short-lived. The worker's management store lives until shutdown or restore.
    private readonly ConcurrentDictionary<(Guid Organization, string App), (string? Host, int Port, string? Database)> importedCooldowns = new();

    public async Task ImportLegacyGitHubCooldownsAsync(Guid organization, string app, Sc02AssessmentLeaseStore leases,
        CancellationToken token)
    {
        var location = leases.DatabaseLocation;
        if (importedCooldowns.TryGetValue((organization, app), out var previous) && previous == location) return;
        foreach (var (bucket, until) in await leases.ReadLegacyGitHubCooldownsAsync(token))
            await SaveGitHubCooldownAsync(app, bucket, until, token);
        importedCooldowns[(organization, app)] = location;
    }

    public async Task<Sc02AssessmentRequest> GetOrCreateDraftAsync(Guid accountId, Guid organizationId,
        Guid scopeId, long revision, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            INSERT INTO assessment_draft (account_id, organization_id, scope_id, scope_revision)
            VALUES (@account, @organization, @scope, @revision)
            ON CONFLICT (account_id, organization_id) WHERE active DO UPDATE SET active = assessment_draft.active
            RETURNING request_key, scope_id, scope_revision
            """);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("scope", scopeId);
        cmd.Parameters.AddWithValue("revision", revision);
        await using var row = await cmd.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        return new Sc02AssessmentRequest(row.GetGuid(0), row.GetGuid(1), row.GetInt64(2));
    }

    public async Task<AssessmentDraft?> ReadDraftAsync(Guid accountId, Guid organizationId, Guid? key,
        CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT request_key, scope_id, scope_revision, active OR migration_recoverable FROM assessment_draft
            WHERE account_id = @account AND organization_id = @organization
              AND (request_key = @key OR (@key IS NULL AND active))
            """);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("key", NpgsqlDbType.Uuid, (object?)key ?? DBNull.Value);
        await using var row = await cmd.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new AssessmentDraft(new Sc02AssessmentRequest(row.GetGuid(0), row.GetGuid(1), row.GetInt64(2)), row.GetBoolean(3)) : null;
    }

    public async Task<IReadOnlyList<AssessmentDraft>> ReadInactiveDraftsAsync(Guid accountId, Guid organizationId,
        CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT request_key, scope_id, scope_revision, migration_recoverable FROM assessment_draft
            WHERE account_id = @account AND organization_id = @organization AND NOT active
            ORDER BY request_key
            """);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("organization", organizationId);
        var drafts = new List<AssessmentDraft>();
        await using var rows = await cmd.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            drafts.Add(new AssessmentDraft(new Sc02AssessmentRequest(rows.GetGuid(0), rows.GetGuid(1), rows.GetInt64(2)), rows.GetBoolean(3)));
        return drafts;
    }

    public async Task ResetDraftAsync(Guid accountId, Guid organizationId, Guid key, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            UPDATE assessment_draft SET active = false
            WHERE account_id = @account AND organization_id = @organization AND request_key = @key AND active
            """);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("key", key);
        await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task<long[]> ReadGitHubCooldownsAsync(string appIdentity, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT installation_id FROM github_api_cooldown
            WHERE app_identity = @app AND retry_not_before > statement_timestamp()
            """);
        cmd.Parameters.AddWithValue("app", appIdentity);
        var blocked = new List<long>();
        await using var row = await cmd.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token))
            blocked.Add(row.GetInt64(0));
        return blocked.ToArray();
    }

    public async Task SaveGitHubCooldownAsync(string appIdentity, long installationId, DateTime retryNotBefore,
        CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            INSERT INTO github_api_cooldown (app_identity, installation_id, retry_not_before)
            VALUES (@app, @installation, @until)
            ON CONFLICT (app_identity, installation_id) DO UPDATE
            SET retry_not_before = GREATEST(github_api_cooldown.retry_not_before, EXCLUDED.retry_not_before)
            """);
        cmd.Parameters.AddWithValue("app", appIdentity);
        cmd.Parameters.AddWithValue("installation", installationId);
        cmd.Parameters.AddWithValue("until", retryNotBefore);
        await cmd.ExecuteNonQueryAsync(token);
    }

    public NpgsqlDataSource CreateBoundTenantDataSource(Guid organizationId, string connectionString, bool development = false)
    {
        var builder = new NpgsqlDataSourceBuilder(DatabaseConnections.Settings(connectionString, development).ConnectionString);
        var databaseName = builder.ConnectionStringBuilder.Database;
        if (organizationId == Guid.Empty || string.IsNullOrWhiteSpace(databaseName))
            throw new InvalidOperationException("The organization and tenant database must be specified.");

        return builder.UsePhysicalConnectionInitializer(
            _ => throw new NotSupportedException("Tenant connections must be opened asynchronously."),
            async connection =>
            {
                if (!await IsTenantReadyAsync(organizationId, databaseName, CancellationToken.None))
                    throw new TenantDatabaseUnavailableException("The tenant database is not registered as ready for this organization.");

                await using var identity = new NpgsqlCommand("""
                    SELECT EXISTS (SELECT 1 FROM tenant_identity
                        WHERE singleton AND organization_id = @organization AND current_database()::text = @database)
                    """, connection);
                identity.Parameters.AddWithValue("organization", organizationId);
                identity.Parameters.AddWithValue("database", databaseName);
                if (await identity.ExecuteScalarAsync() is not true)
                    throw new TenantDatabaseUnavailableException("The tenant database identity does not match this organization.");
                if (!development && !await HasRequiredTenantSchemaAsync(connection, CancellationToken.None))
                    throw new TenantDatabaseUnavailableException("The tenant schema or pending job limit is not ready.");
            }).Build();
    }

    public static async Task<bool> HasRequiredTenantSchemaAsync(NpgsqlConnection connection, CancellationToken token)
    {
        await using var ready = new NpgsqlCommand("""
            SELECT pending_job_limit > 0
                AND to_regprocedure('record_assessment_access(uuid,uuid,uuid,uuid,text)') IS NOT NULL
                AND EXISTS (SELECT FROM pg_catalog.pg_attribute
                    WHERE attrelid = to_regclass('check_result') AND attname = 'effective_question' AND NOT attisdropped)
            FROM tenant_identity WHERE singleton
            """, connection) { CommandTimeout = 3 };
        try
        {
            return await ready.ExecuteScalarAsync(token) is true;
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    public async Task<bool> IsTenantReadyAsync(Guid organizationId, string databaseName, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT 1 FROM organization_directory
            WHERE organization_id = @organization AND database_name = @database AND status = 'Ready'
            """);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("database", databaseName);
        return await cmd.ExecuteScalarAsync(token) is int;
    }

    public async Task<(Guid AccountId, Guid SessionId)?> StartSessionAsync(long githubUserId, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            WITH signed_in AS (
                INSERT INTO account (account_id, github_user_id) SELECT gen_random_uuid(), @github WHERE @github > 0
                ON CONFLICT (github_user_id) DO UPDATE SET github_user_id = EXCLUDED.github_user_id RETURNING account_id
            )
            INSERT INTO session (session_id, account_id)
            SELECT gen_random_uuid(), account_id FROM signed_in
            RETURNING account_id, session_id
            """);
        cmd.Parameters.AddWithValue("github", githubUserId);
        await using var row = await cmd.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetGuid(0), row.GetGuid(1)) : null;
    }

    public async Task<long?> ReadGitHubUserIdAsync(Guid account, CancellationToken token)
    {
        await using var query = management.CreateCommand("SELECT github_user_id FROM account WHERE account_id = @account");
        query.Parameters.AddWithValue("account", account);
        return await query.ExecuteScalarAsync(token) as long?;
    }

    public async Task<DateTime?> ValidateSessionAsync(Guid accountId, Guid sessionId, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT statement_timestamp() FROM session
            WHERE session_id = @session AND account_id = @account AND revoked_at IS NULL
                AND started_at > statement_timestamp() - interval '8 hours'
                AND last_activity_at > statement_timestamp() - interval '30 minutes'
            """);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("session", sessionId);
        return await cmd.ExecuteScalarAsync(token) is DateTime validatedAt ? validatedAt : null;
    }

    public async Task RecordSessionActivityAsync(Guid accountId, Guid sessionId, DateTime validatedAt, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            UPDATE session SET last_activity_at = GREATEST(last_activity_at, @validated_at)
            WHERE session_id = @session AND account_id = @account AND revoked_at IS NULL
                AND started_at > statement_timestamp() - interval '8 hours'
                AND started_at <= @validated_at AND @validated_at <= statement_timestamp()
                AND last_activity_at > @validated_at - interval '30 minutes'
            """);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("session", sessionId);
        cmd.Parameters.AddWithValue("validated_at", NpgsqlDbType.TimestampTz, validatedAt);
        await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task RevokeSessionAsync(Guid accountId, Guid sessionId, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            UPDATE session SET revoked_at = statement_timestamp()
            WHERE session_id = @session AND account_id = @account AND revoked_at IS NULL
            """);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("session", sessionId);
        await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task<Sc02Membership?> GetMembershipAsync(Guid organizationId, Guid accountId, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT m.membership_id, m.authorization_version, m.role, o.name, d.status
            FROM membership m JOIN organization o USING (organization_id)
            LEFT JOIN organization_directory d USING (organization_id)
            WHERE organization_id = @organization AND m.account_id = @account AND m.status = 'Active'
            """);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("account", accountId);
        await using var row = await cmd.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
            return null;
        return new Sc02Membership(new AssessmentRequester(accountId, row.GetGuid(0), row.GetInt64(1)),
            row.GetString(2), row.GetString(3), row.IsDBNull(4) ? null : row.GetString(4));
    }

    public async Task<IReadOnlyList<(Guid AccountId, long GitHubUserId)>> ReadActiveMembersAsync(Guid organizationId,
        CancellationToken token)
    {
        await using var query = management.CreateCommand("""
            SELECT m.account_id, a.github_user_id FROM membership m JOIN account a USING (account_id)
            WHERE m.organization_id = @organization AND m.status = 'Active' ORDER BY a.github_user_id
            """);
        query.Parameters.AddWithValue("organization", organizationId);
        var members = new List<(Guid AccountId, long GitHubUserId)>();
        await using var rows = await query.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            members.Add((rows.GetGuid(0), rows.GetInt64(1)));
        return members;
    }

    public async Task<bool> IsLinkedAsync(Guid organizationId, Guid connectionId, long githubOwnerId, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT 1 FROM github_link_registry WHERE organization_id = @organization AND connection_id = @connection
                AND github_organization_id = @owner AND status = 'Active'
            """);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("connection", connectionId);
        cmd.Parameters.AddWithValue("owner", githubOwnerId);
        return await cmd.ExecuteScalarAsync(token) is int;
    }

    public async Task<HashSet<(Guid Connection, long Owner)>> ReadActiveLinksAsync(Guid organizationId,
        Guid[] connectionIds, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT connection_id, github_organization_id FROM github_link_registry
            WHERE organization_id = @organization AND connection_id = ANY(@connections) AND status = 'Active'
            """);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("connections", connectionIds);
        var links = new HashSet<(Guid, long)>();
        await using var rows = await cmd.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            links.Add((rows.GetGuid(0), rows.GetInt64(1)));
        return links;
    }

    public async Task<bool> HasAssessmentAuthorityAsync(Guid organizationId, QueuedAssessmentJob job, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT 1 FROM membership m
            WHERE m.organization_id = @organization AND m.account_id = @account AND m.membership_id = @membership
                AND m.status = 'Active' AND m.role IN ('Admin', 'Evaluator')
                AND @version BETWEEN m.assessment_history_since_version AND m.authorization_version
                AND NOT EXISTS (SELECT 1 FROM revocation_request r WHERE r.organization_id = m.organization_id
                    AND r.membership_id = m.membership_id AND r.operation = 'run_assessment' AND r.revocation_version > @version)
            """);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("account", job.RequesterAccountId);
        cmd.Parameters.AddWithValue("membership", job.MembershipId);
        cmd.Parameters.AddWithValue("version", job.AuthorizationVersion);
        return await cmd.ExecuteScalarAsync(token) is int;
    }

    public async Task<AssessmentRevocation?> FindPendingRevocationAsync(Guid organizationId, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            SELECT revocation_id, membership_id, revocation_version FROM revocation_request
            WHERE organization_id = @organization AND operation = 'run_assessment' AND applied_at IS NULL
            ORDER BY requested_at, revocation_id LIMIT 1
            """);
        cmd.Parameters.AddWithValue("organization", organizationId);
        await using var row = await cmd.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new AssessmentRevocation(row.GetGuid(0), row.GetGuid(1), row.GetInt64(2)) : null;
    }

    public async Task MarkRevocationAppliedAsync(Guid organizationId, Guid revocationId, CancellationToken token)
    {
        await using var cmd = management.CreateCommand("""
            UPDATE revocation_request SET applied_at = statement_timestamp()
            WHERE organization_id = @organization AND revocation_id = @revocation AND applied_at IS NULL
            """);
        cmd.Parameters.AddWithValue("organization", organizationId);
        cmd.Parameters.AddWithValue("revocation", revocationId);
        await cmd.ExecuteNonQueryAsync(token);
    }
}
