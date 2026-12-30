using Npgsql;
using NpgsqlTypes;

namespace Vanta.Persistence.Tests;

public sealed class PolicyVersionStoreTests : IAsyncLifetime
{
    private const string ConnectionEnvironmentVariable = "VANTA_POSTGRES_TEST_CONNECTION";
    private readonly string schema = "vanta_policy_" + Guid.NewGuid().ToString("N");
    private readonly Guid policyId = Guid.NewGuid();
    private readonly Guid legacyVersionId = Guid.NewGuid();
    private readonly Guid approver = Guid.NewGuid();
    private NpgsqlDataSource database = null!;

    [PostgresFact]
    public async Task ConcurrentApprovalsKeepTheLegacyVersionAndWriteOneAuditEvent()
    {
        await using var web = CreateRoleDataSource("web");
        await using (var routine = database.CreateCommand(
            "SELECT to_regprocedure('approve_policy_version(uuid,uuid,text,uuid,jsonb)') IS NOT NULL"))
            Assert.Equal(true, await routine.ExecuteScalarAsync());
        var approvals = await Task.WhenAll(ApproveAsync(web, legacyVersionId), ApproveAsync(web, legacyVersionId));
        var newId = Assert.IsType<Guid>(Assert.Single(approvals, approval => approval is not null));
        Assert.Null(await ApproveAsync(web, legacyVersionId));

        await using var read = database.CreateCommand("""
            SELECT policy_version_id, version_number, name, approved_by, requirements #>> '{SC-02,requiredApprovals}'
            FROM policy_version WHERE policy_id = @policy ORDER BY version_number
            """);
        read.Parameters.AddWithValue("policy", policyId);
        await using (var rows = await read.ExecuteReaderAsync())
        {
            Assert.True(await rows.ReadAsync());
            Assert.Equal(legacyVersionId, rows.GetGuid(0));
            Assert.Equal(1, rows.GetInt32(1));
            Assert.True(rows.IsDBNull(2));
            Assert.True(rows.IsDBNull(3));
            Assert.Equal("1", rows.GetString(4));
            Assert.True(await rows.ReadAsync());
            Assert.Equal(newId, rows.GetGuid(0));
            Assert.Equal(2, rows.GetInt32(1));
            Assert.Equal("حماية الفروع", rows.GetString(2));
            Assert.Equal(approver, rows.GetGuid(3));
            Assert.Equal("2", rows.GetString(4));
            Assert.False(await rows.ReadAsync());
        }

        await using var audit = database.CreateCommand("""
            SELECT e.actor_account_id, e.action, e.target_kind, e.target_key,
                e.occurred_at = p.approved_at
            FROM tenant_audit_event e LEFT JOIN policy_version p ON p.policy_version_id::text = e.target_key
            """);
        await using var events = await audit.ExecuteReaderAsync();
        Assert.True(await events.ReadAsync());
        Assert.Equal(approver, events.GetGuid(0));
        Assert.Equal("approve_policy", events.GetString(1));
        Assert.Equal("policy_version", events.GetString(2));
        Assert.Equal(newId.ToString(), events.GetString(3));
        Assert.True(events.GetBoolean(4));
        Assert.False(await events.ReadAsync());
    }

    [PostgresFact]
    public async Task AuditWriteFailureRollsBackTheApproval()
    {
        await using var web = CreateRoleDataSource("web");
        await using (var reject = database.CreateCommand("ALTER TABLE tenant_audit_event ADD CHECK (action <> 'approve_policy')"))
            await reject.ExecuteNonQueryAsync();

        var failure = await Assert.ThrowsAsync<PostgresException>(() => ApproveAsync(web, null));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);

        await using var count = database.CreateCommand("SELECT count(*) FROM policy_version");
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task DatabaseRolesCannotBypassTheApprovalRoutine()
    {
        await using var worker = CreateRoleDataSource("worker");
        var denied = await Assert.ThrowsAsync<PostgresException>(() => ApproveAsync(worker, null));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);

        await using var web = CreateRoleDataSource("web");
        await using var modify = web.CreateCommand("UPDATE policy_version SET name = 'تعديل مباشر'");
        denied = await Assert.ThrowsAsync<PostgresException>(() => modify.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await using var audit = web.CreateCommand("""
            INSERT INTO tenant_audit_event (action, target_kind, target_key)
            VALUES ('approve_policy', 'policy_version', 'direct')
            """);
        denied = await Assert.ThrowsAsync<PostgresException>(() => audit.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    public async Task InitializeAsync()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable)!);
        await using (var setup = NpgsqlDataSource.Create(settings.ConnectionString))
        await using (var create = setup.CreateCommand($"CREATE SCHEMA {schema}"))
            await create.ExecuteNonQueryAsync();

        settings.SearchPath = schema;
        database = NpgsqlDataSource.Create(settings.ConnectionString);
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.sql").Order(StringComparer.Ordinal))
        {
            await using var migration = database.CreateCommand(await File.ReadAllTextAsync(path));
            await migration.ExecuteNonQueryAsync();
            if (Path.GetFileName(path) == "013_repair_plans.sql")
            {
                await using var seed = database.CreateCommand("""
                    INSERT INTO policy_version (policy_version_id, policy_id, version_number, requirements)
                    VALUES (@version, @policy, 1, '{"SC-02":{"requiredApprovals":1}}')
                    """);
                seed.Parameters.AddWithValue("version", legacyVersionId);
                seed.Parameters.AddWithValue("policy", policyId);
                await seed.ExecuteNonQueryAsync();
            }
        }
        await using var grant = database.CreateCommand($"""
            CREATE ROLE {schema}_web NOLOGIN;
            CREATE ROLE {schema}_worker NOLOGIN;
            CALL grant_sc02_runtime('{schema}_web', '{schema}_worker');
            """);
        await grant.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (database is null)
            return;

        await using (database)
        await using (var drop = database.CreateCommand($"""
            DROP SCHEMA {schema} CASCADE;
            DROP ROLE IF EXISTS {schema}_web, {schema}_worker;
            """))
            await drop.ExecuteNonQueryAsync();
    }

    private NpgsqlDataSource CreateRoleDataSource(string role) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Options = $"-c role={schema}_{role}"
        }.ConnectionString);

    private async Task<Guid?> ApproveAsync(NpgsqlDataSource source, Guid? previous)
    {
        await using var cmd = source.CreateCommand("SELECT approve_policy_version(@approval, @previous, @name, @approver, @requirements)");
        cmd.Parameters.AddWithValue("approval", Guid.NewGuid());
        cmd.Parameters.AddWithValue("previous", NpgsqlDbType.Uuid, (object?)previous ?? DBNull.Value);
        cmd.Parameters.AddWithValue("name", "حماية الفروع");
        cmd.Parameters.AddWithValue("approver", approver);
        cmd.Parameters.AddWithValue("requirements", NpgsqlDbType.Jsonb, """{"SC-02":{"requiredApprovals":2}}""");
        return await cmd.ExecuteScalarAsync() as Guid?;
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable)))
                Skip = $"Set {ConnectionEnvironmentVariable} to an isolated PostgreSQL test database.";
        }
    }
}
