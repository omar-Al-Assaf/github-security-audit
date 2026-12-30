using Npgsql;

namespace Vanta.Persistence;

public sealed record OrganizationDirectoryEntry(Guid Id, string Name, string Database, string Status,
    string? Endpoint, string? WebCredential, string? WorkerCredential);
public sealed record OrganizationMember(Guid Id, long GitHubUserId, string Role, string Status, long Revision);
public sealed record OrganizationInvitation(Guid Id, Guid OrganizationId, string OrganizationName, string Login, string Role,
    DateTime ExpiresAt, string Status);

public sealed class OrganizationStore(NpgsqlDataSource management)
{
    private const string DirectoryColumns = "o.organization_id, o.name, d.database_name, d.status, d.endpoint, d.web_credential_ref, d.worker_credential_ref";

    public async Task<Guid?> CreateAsync(Guid actor, Guid requestKey, string name, int accountLimit, int pendingLimit, CancellationToken token)
    {
        name = name.Trim();
        if (actor == Guid.Empty || requestKey == Guid.Empty || name.Length == 0 || name.Contains('\0') || accountLimit < 1 || pendingLimit < 1)
            return null;
        await using var connection = await management.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var quota = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('vanta:organization-creation', 0))", connection, transaction))
            await quota.ExecuteNonQueryAsync(token);
        await using (var existing = new NpgsqlCommand("SELECT organization_id, name FROM organization WHERE created_by = @actor AND create_request_key = @key", connection, transaction))
        {
            existing.Parameters.AddWithValue("actor", actor);
            existing.Parameters.AddWithValue("key", requestKey);
            await using var row = await existing.ExecuteReaderAsync(token);
            if (await row.ReadAsync(token))
                return row.GetString(1) == name ? row.GetGuid(0) : null;
        }

        var id = Guid.NewGuid();
        await using var create = new NpgsqlCommand("""
            WITH created AS (
                INSERT INTO organization (organization_id, name, created_by, create_request_key)
                SELECT @id, @name, @actor, @key
                WHERE (SELECT count(*) FROM organization WHERE created_by = @actor) < @account_limit
                  AND (SELECT count(*) FROM organization_directory WHERE status IN ('Pending', 'Provisioning', 'Failed')) < @pending_limit
                RETURNING organization_id
            ), first_admin AS (
                INSERT INTO membership (membership_id, organization_id, account_id, role, status)
                SELECT gen_random_uuid(), organization_id, @actor, 'Admin', 'Active' FROM created
            ), pending AS (
                INSERT INTO organization_directory (organization_id, database_name, status)
                SELECT organization_id, @database, 'Pending' FROM created
            ), audited AS (
                INSERT INTO management_audit_event (organization_id, actor_account_id, action, target_kind, target_key)
                SELECT organization_id, @actor, 'create_organization', 'organization', organization_id::text FROM created
            )
            SELECT organization_id FROM created
            """, connection, transaction);
        create.Parameters.AddWithValue("id", id);
        create.Parameters.AddWithValue("name", name);
        create.Parameters.AddWithValue("actor", actor);
        create.Parameters.AddWithValue("key", requestKey);
        create.Parameters.AddWithValue("database", "vanta_" + id.ToString("N"));
        create.Parameters.AddWithValue("account_limit", accountLimit);
        create.Parameters.AddWithValue("pending_limit", pendingLimit);
        if (await create.ExecuteScalarAsync(token) is not Guid saved)
            return null;
        await transaction.CommitAsync(token);
        return saved;
    }

    public async Task<IReadOnlyList<(OrganizationDirectoryEntry Organization, string Role)>> ListForAccountAsync(Guid account, CancellationToken token)
    {
        await using var command = management.CreateCommand($"""
            SELECT {DirectoryColumns}, m.role FROM organization o JOIN organization_directory d USING (organization_id)
            JOIN membership m USING (organization_id) WHERE m.account_id = @account AND m.status = 'Active'
            ORDER BY o.name, o.organization_id
            """);
        command.Parameters.AddWithValue("account", account);
        var result = new List<(OrganizationDirectoryEntry, string)>();
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            result.Add((ReadDirectory(rows), rows.GetString(7)));
        return result;
    }

    public async Task<IReadOnlyList<Guid>> ReadReadyIdsAsync(CancellationToken token)
    {
        await using var command = management.CreateCommand("SELECT organization_id FROM organization_directory WHERE status = 'Ready' ORDER BY organization_id");
        await using var rows = await command.ExecuteReaderAsync(token);
        var ids = new List<Guid>();
        while (await rows.ReadAsync(token))
            ids.Add(rows.GetGuid(0));
        return ids;
    }

    public async Task<OrganizationDirectoryEntry?> ReadAsync(Guid id, CancellationToken token)
    {
        await using var command = management.CreateCommand($"""
            SELECT {DirectoryColumns} FROM organization o JOIN organization_directory d USING (organization_id)
            WHERE organization_id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadDirectory(row) : null;
    }

    internal async Task<(string Database, string Endpoint, string Credential)?> ReadReadyConnectionAsync(
        Guid id, bool worker, CancellationToken token)
    {
        var credentialColumn = worker ? "worker_credential_ref" : "web_credential_ref";
        await using var command = management.CreateCommand($"""
            SELECT database_name, endpoint, {credentialColumn} FROM organization_directory
            WHERE organization_id = @id AND status = 'Ready'
            """);
        command.Parameters.AddWithValue("id", id);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetString(0), row.GetString(1), row.GetString(2)) : null;
    }

    public async Task<IReadOnlyList<OrganizationMember>> ReadMembersAsync(Guid organization, CancellationToken token)
    {
        await using var command = management.CreateCommand("""
            SELECT m.membership_id, a.github_user_id, m.role, m.status, m.authorization_version
            FROM membership m JOIN account a USING (account_id) WHERE m.organization_id = @organization ORDER BY a.github_user_id
            """);
        command.Parameters.AddWithValue("organization", organization);
        var members = new List<OrganizationMember>();
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            members.Add(new(rows.GetGuid(0), rows.GetInt64(1), rows.GetString(2), rows.GetString(3), rows.GetInt64(4)));
        return members;
    }

    public async Task<Guid?> InviteAsync(Guid organization, Guid actor, long userId, string login, string role, CancellationToken token)
    {
        if (!IsRole(role) || userId <= 0)
            return null;
        await using var connection = await management.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await LockOrganizationAsync(connection, transaction, organization, token) || !await IsAdminAsync(connection, transaction, organization, actor, token))
            return null;
        await using (var expire = new NpgsqlCommand("""
            UPDATE invitation SET status = 'Expired' WHERE organization_id = @org AND github_user_id = @user
              AND status = 'Pending' AND expires_at <= statement_timestamp()
            """, connection, transaction))
        {
            expire.Parameters.AddWithValue("org", organization);
            expire.Parameters.AddWithValue("user", userId);
            await expire.ExecuteNonQueryAsync(token);
        }
        await using var insert = new NpgsqlCommand("""
            INSERT INTO invitation (organization_id, issuer_account_id, github_user_id, github_login, role)
            SELECT @org, @actor, @user, @login, @role WHERE NOT EXISTS (
                SELECT 1 FROM membership m JOIN account a USING (account_id) WHERE m.organization_id = @org AND a.github_user_id = @user)
            ON CONFLICT (organization_id, github_user_id) WHERE status = 'Pending' DO NOTHING RETURNING invitation_id
            """, connection, transaction);
        insert.Parameters.AddWithValue("org", organization);
        insert.Parameters.AddWithValue("actor", actor);
        insert.Parameters.AddWithValue("user", userId);
        insert.Parameters.AddWithValue("login", login);
        insert.Parameters.AddWithValue("role", role);
        if (await insert.ExecuteScalarAsync(token) is not Guid id)
            return null;
        await AuditAsync(connection, transaction, organization, actor, "create_invitation", "invitation", id, token);
        await transaction.CommitAsync(token);
        return id;
    }

    public async Task<IReadOnlyList<OrganizationInvitation>> ReadInvitationsAsync(Guid id, CancellationToken token)
    {
        await using var command = management.CreateCommand(InvitationQuery + " WHERE i.organization_id = @id ORDER BY i.created_at DESC");
        command.Parameters.AddWithValue("id", id);
        var invitations = new List<OrganizationInvitation>();
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            invitations.Add(ReadInvitation(rows));
        return invitations;
    }

    public async Task<OrganizationInvitation?> ReadInvitationForAccountAsync(Guid id, Guid account, CancellationToken token)
    {
        await using var command = management.CreateCommand(InvitationQuery + """
             JOIN account a ON a.github_user_id = i.github_user_id AND a.account_id = @account
             WHERE i.invitation_id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("account", account);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadInvitation(row) : null;
    }

    public async Task<Guid?> AcceptInvitationAsync(Guid id, Guid account, CancellationToken token)
    {
        var invitation = await ReadInvitationForAccountAsync(id, account, token);
        if (invitation is null)
            return null;
        await using var connection = await management.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await LockOrganizationAsync(connection, transaction, invitation.OrganizationId, token))
            return null;
        await using var accept = new NpgsqlCommand("""
            WITH added AS (
                INSERT INTO membership (membership_id, organization_id, account_id, role, status)
                SELECT gen_random_uuid(), i.organization_id, a.account_id, i.role, 'Active'
                FROM invitation i JOIN account a ON a.github_user_id = i.github_user_id
                JOIN membership issuer ON issuer.organization_id = i.organization_id AND issuer.account_id = i.issuer_account_id
                WHERE i.invitation_id = @id AND i.organization_id = @org AND a.account_id = @account
                  AND i.status = 'Pending' AND i.expires_at > statement_timestamp()
                  AND issuer.status = 'Active' AND issuer.role = 'Admin'
                ON CONFLICT (organization_id, account_id) DO NOTHING RETURNING membership_id
            )
            UPDATE invitation SET status = 'Accepted' WHERE invitation_id = @id AND EXISTS (SELECT FROM added)
            RETURNING invitation_id
            """, connection, transaction);
        accept.Parameters.AddWithValue("id", id);
        accept.Parameters.AddWithValue("org", invitation.OrganizationId);
        accept.Parameters.AddWithValue("account", account);
        if (await accept.ExecuteScalarAsync(token) is not Guid)
            return null;
        await AuditAsync(connection, transaction, invitation.OrganizationId, account, "accept_invitation", "invitation", id, token);
        await transaction.CommitAsync(token);
        return invitation.OrganizationId;
    }

    public async Task<bool> CancelInvitationAsync(Guid organization, Guid actor, Guid id, CancellationToken token)
    {
        await using var connection = await management.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await LockOrganizationAsync(connection, transaction, organization, token) || !await IsAdminAsync(connection, transaction, organization, actor, token))
            return false;
        await using var cancel = new NpgsqlCommand("""
            UPDATE invitation SET status = 'Cancelled' WHERE invitation_id = @id AND organization_id = @org
              AND status = 'Pending' AND expires_at > statement_timestamp()
            """, connection, transaction);
        cancel.Parameters.AddWithValue("id", id);
        cancel.Parameters.AddWithValue("org", organization);
        if (await cancel.ExecuteNonQueryAsync(token) != 1)
            return false;
        await AuditAsync(connection, transaction, organization, actor, "cancel_invitation", "invitation", id, token);
        await transaction.CommitAsync(token);
        return true;
    }

    public async Task<bool> UpdateMemberAsync(Guid organization, Guid actor, Guid id, long revision, string role, string status, CancellationToken token)
    {
        if (!IsRole(role) || status is not ("Active" or "Disabled"))
            return false;
        await using var connection = await management.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await LockOrganizationAsync(connection, transaction, organization, token) || !await IsAdminAsync(connection, transaction, organization, actor, token))
            return false;
        await using var update = new NpgsqlCommand("""
            UPDATE membership m SET role = @role, status = @status
            WHERE m.membership_id = @id AND m.organization_id = @org AND m.authorization_version = @revision
              AND (m.role <> 'Admin' OR m.status <> 'Active' OR (@role = 'Admin' AND @status = 'Active')
                   OR EXISTS (SELECT FROM membership other WHERE other.organization_id = @org AND other.membership_id <> @id
                              AND other.role = 'Admin' AND other.status = 'Active'))
            """, connection, transaction);
        update.Parameters.AddWithValue("id", id);
        update.Parameters.AddWithValue("org", organization);
        update.Parameters.AddWithValue("role", role);
        update.Parameters.AddWithValue("status", status);
        update.Parameters.AddWithValue("revision", revision);
        if (await update.ExecuteNonQueryAsync(token) != 1)
            return false;
        await AuditAsync(connection, transaction, organization, actor, "update_membership", "membership", id, token);
        await transaction.CommitAsync(token);
        return true;
    }

    internal static async Task<bool> LockOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid org, CancellationToken token)
    {
        await using var query = new NpgsqlCommand("SELECT organization_id FROM organization WHERE organization_id = @org FOR UPDATE", connection, transaction);
        query.Parameters.AddWithValue("org", org);
        return await query.ExecuteScalarAsync(token) is Guid;
    }

    internal static async Task<bool> IsAdminAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid org, Guid actor, CancellationToken token)
    {
        await using var query = new NpgsqlCommand("SELECT 1 FROM membership WHERE organization_id = @org AND account_id = @actor AND role = 'Admin' AND status = 'Active'", connection, transaction);
        query.Parameters.AddWithValue("org", org);
        query.Parameters.AddWithValue("actor", actor);
        return await query.ExecuteScalarAsync(token) is int;
    }

    public async Task<IReadOnlyList<OrganizationAuditEntry>> ReadAuditAsync(Guid organization, AuditPosition? before, int limit, CancellationToken token)
    {
        await using var query = management.CreateCommand("""
            SELECT actor_account_id, action, target_kind, target_key, occurred_at, 0 AS source, audit_event_id
            FROM management_audit_event WHERE organization_id = @organization
                AND (@before_at IS NULL OR (occurred_at, 0, audit_event_id) < (@before_at, @before_source, @before_id))
            ORDER BY occurred_at DESC, audit_event_id DESC LIMIT @limit
            """);
        query.Parameters.AddWithValue("organization", organization);
        return await OrganizationAuditEntry.ReadPageAsync(query, before, limit, token);
    }

    internal static async Task AuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid org, Guid actor,
        string action, string kind, Guid target, CancellationToken token)
    {
        await using var write = new NpgsqlCommand("""
            INSERT INTO management_audit_event (organization_id, actor_account_id, action, target_kind, target_key)
            VALUES (@org, @actor, @action, @kind, @key)
            """, connection, transaction);
        write.Parameters.AddWithValue("org", org);
        write.Parameters.AddWithValue("actor", actor);
        write.Parameters.AddWithValue("action", action);
        write.Parameters.AddWithValue("kind", kind);
        write.Parameters.AddWithValue("key", target.ToString("D"));
        await write.ExecuteNonQueryAsync(token);
    }

    private static bool IsRole(string role) => role is "Admin" or "Evaluator" or "Reviewer";
    internal static OrganizationDirectoryEntry ReadDirectory(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetString(1), row.GetString(2),
        row.GetString(3), row.IsDBNull(4) ? null : row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5), row.IsDBNull(6) ? null : row.GetString(6));
    private const string InvitationQuery = """
        SELECT i.invitation_id, i.organization_id, o.name, i.github_login, i.role, i.expires_at,
            CASE WHEN i.status = 'Pending' AND i.expires_at <= statement_timestamp() THEN 'Expired' ELSE i.status END
        FROM invitation i JOIN organization o USING (organization_id)
        """;
    private static OrganizationInvitation ReadInvitation(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetGuid(1),
        row.GetString(2), row.GetString(3), row.GetString(4), row.GetDateTime(5), row.GetString(6));
}
