using System.Security.Cryptography;
using Npgsql;

namespace Vanta.Persistence;

public sealed class OrganizationProvisioner(NpgsqlDataSource management, string maintenance, string webDirectory, string workerDirectory, bool development = false, int? pendingJobLimit = null)
{
    public async Task<bool> RunNextAsync(CancellationToken token)
    {
        await using var pending = management.CreateCommand("""
            SELECT organization_id FROM organization_directory WHERE status IN ('Pending', 'Provisioning', 'Failed')
              AND retry_at <= clock_timestamp() ORDER BY retry_at, organization_id LIMIT 1
            """);
        if (await pending.ExecuteScalarAsync(token) is not Guid organization)
            return false;
        await using var coordination = await management.OpenConnectionAsync(token);
        await using var grab = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@key, 0))", coordination);
        grab.Parameters.AddWithValue("key", "vanta:tenant:" + organization.ToString("D"));
        if (await grab.ExecuteScalarAsync(token) is not true)
            return false;
        try
        {
            await using var advance = new NpgsqlCommand("""
                UPDATE organization_directory SET status = 'Provisioning', failure_reason = NULL,
                    retry_at = clock_timestamp() + interval '30 seconds'
                WHERE organization_id = @org AND status IN ('Pending', 'Provisioning', 'Failed') AND retry_at <= clock_timestamp()
                RETURNING database_name
                """, coordination);
            advance.Parameters.AddWithValue("org", organization);
            if (await advance.ExecuteScalarAsync(token) is not string database)
                return false;
            try
            {
                var (endpoint, web, worker) = await ProvisionAsync(organization, database, token);
                await using var ready = new NpgsqlCommand("""
                    UPDATE organization_directory SET status = 'Ready', endpoint = @endpoint, web_credential_ref = @web,
                        worker_credential_ref = @worker, failure_reason = NULL WHERE organization_id = @org
                    """, coordination);
                ready.Parameters.AddWithValue("endpoint", endpoint);
                ready.Parameters.AddWithValue("web", web);
                ready.Parameters.AddWithValue("worker", worker);
                ready.Parameters.AddWithValue("org", organization);
                await ready.ExecuteNonQueryAsync(token);
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                await using var failed = new NpgsqlCommand("""
                    UPDATE organization_directory SET status = 'Failed', failure_reason = @failure,
                        retry_at = clock_timestamp() + interval '30 seconds' WHERE organization_id = @org
                    """, coordination);
                failed.Parameters.AddWithValue("failure", ex is PostgresException postgres ? $"PostgreSQL:{postgres.SqlState}" : ex.GetType().Name);
                failed.Parameters.AddWithValue("org", organization);
                await failed.ExecuteNonQueryAsync(token);
            }
            return true;
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@key, 0))", coordination);
            release.Parameters.AddWithValue("key", "vanta:tenant:" + organization.ToString("D"));
            await release.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private async Task<(string Endpoint, string Web, string Worker)> ProvisionAsync(Guid org, string database, CancellationToken token)
    {
        if (pendingJobLimit is <= 0 || !development && pendingJobLimit is null)
            throw new InvalidOperationException("A positive pending job limit is required for provisioning.");
        var prefix = "vanta_" + org.ToString("N");
        if (database != prefix)
            throw new InvalidOperationException("Unexpected database recorded for automatic provisioning.");
        var settings = DatabaseConnections.Settings(maintenance, development);
        settings.Pooling = false;
        var tenant = new NpgsqlConnectionStringBuilder(settings.ConnectionString) { Database = database, SearchPath = "public" };
        var web = prefix + "_web";
        var worker = prefix + "_worker";
        var webCredentials = await WriteCredentialAsync(tenant, webDirectory, web, token);
        var workerCredentials = await WriteCredentialAsync(tenant, workerDirectory, worker, token);
        await using (var cluster = new NpgsqlConnection(settings.ConnectionString))
        {
            await cluster.OpenAsync(token);
            await EnsureRoleAsync(cluster, webCredentials, token);
            await EnsureRoleAsync(cluster, workerCredentials, token);
            await using var existing = new NpgsqlCommand("SELECT pg_get_userbyid(datdba) = current_user FROM pg_database WHERE datname = @database", cluster);
            existing.Parameters.AddWithValue("database", database);
            var owned = await existing.ExecuteScalarAsync(token);
            if (owned is null)
                await ExecuteAsync(cluster, $"CREATE DATABASE {Quote(database)} WITH ALLOW_CONNECTIONS false", token);
            else if (owned is not true)
                throw new InvalidOperationException("The recorded database is owned by another identity.");
            await ExecuteAsync(cluster, $"REVOKE ALL ON DATABASE {Quote(database)} FROM PUBLIC", token);
            await ExecuteAsync(cluster, $"GRANT CONNECT ON DATABASE {Quote(database)} TO {Quote(web)}, {Quote(worker)}", token);
            await ExecuteAsync(cluster, $"ALTER DATABASE {Quote(database)} WITH ALLOW_CONNECTIONS true", token);
        }
        await using (var owner = new NpgsqlConnection(tenant.ConnectionString))
        {
            await owner.OpenAsync(token);
            await ExecuteAsync(owner, "REVOKE CREATE ON SCHEMA public FROM PUBLIC", token);
            await MigrateAsync(owner, token);
            await using var initialize = new NpgsqlCommand("""
                INSERT INTO tenant_identity (organization_id, pending_job_limit) VALUES (@org, @limit)
                ON CONFLICT (singleton) DO UPDATE SET pending_job_limit = EXCLUDED.pending_job_limit
                    WHERE tenant_identity.organization_id = EXCLUDED.organization_id
                      AND tenant_identity.pending_job_limit IS NULL;
                CALL grant_sc02_runtime(@web::name, @worker::name);
                """, owner);
            initialize.Parameters.AddWithValue("org", org);
            initialize.Parameters.AddWithValue("limit", NpgsqlTypes.NpgsqlDbType.Integer, (object?)pendingJobLimit ?? DBNull.Value);
            initialize.Parameters.AddWithValue("web", web);
            initialize.Parameters.AddWithValue("worker", worker);
            await initialize.ExecuteNonQueryAsync(token);
        }
        await VerifyAsync(webCredentials, org, token);
        await VerifyAsync(workerCredentials, org, token);
        return (tenant.Host!, web, worker);
    }

    private static async Task MigrateAsync(NpgsqlConnection owner, CancellationToken token)
    {
        await ExecuteAsync(owner, "CREATE TABLE IF NOT EXISTS tenant_schema_migration (name text PRIMARY KEY)", token);
        var assembly = typeof(OrganizationProvisioner).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith("Vanta.Persistence.Migrations.", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            await using var transaction = await owner.BeginTransactionAsync(token);
            await using var check = new NpgsqlCommand("INSERT INTO tenant_schema_migration VALUES (@name) ON CONFLICT DO NOTHING RETURNING name", owner, transaction);
            check.Parameters.AddWithValue("name", name);
            if (await check.ExecuteScalarAsync(token) is string)
            {
                using var script = new StreamReader(assembly.GetManifestResourceStream(name)!);
                await using var migration = new NpgsqlCommand(await script.ReadToEndAsync(token), owner, transaction);
                await migration.ExecuteNonQueryAsync(token);
            }
            await transaction.CommitAsync(token);
        }
    }

    private async Task<NpgsqlConnectionStringBuilder> WriteCredentialAsync(NpgsqlConnectionStringBuilder tenant,
        string directory, string role, CancellationToken token)
    {
        var path = Path.Combine(directory, role);
        if (!File.Exists(path))
        {
            var credential = new NpgsqlConnectionStringBuilder(tenant.ConnectionString)
            {
                Username = role, Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Pooling = true,
                Passfile = null
            };
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
                await using (var file = new StreamWriter(new FileStream(temporary, options)))
                    await file.WriteAsync(credential.ConnectionString.AsMemory(), token);
                File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
        }
        var saved = DatabaseConnections.Settings(await File.ReadAllTextAsync(path, token), development);
        if (saved.Database != tenant.Database || saved.Host != tenant.Host || saved.Port != tenant.Port || saved.Username != role
            || saved.Password is null || saved.Password.Length != 64 || saved.Password.Any(character => !char.IsAsciiHexDigit(character)))
            throw new InvalidOperationException("The credential does not match the provisioning request.");
        return saved;
    }

    private static async Task EnsureRoleAsync(NpgsqlConnection cluster, NpgsqlConnectionStringBuilder role, CancellationToken token)
    {
        await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_roles WHERE rolname = @role", cluster);
        exists.Parameters.AddWithValue("role", role.Username!);
        if (await exists.ExecuteScalarAsync(token) is null)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var salted = Rfc2898DeriveBytes.Pbkdf2(role.Password!, salt, 4096, HashAlgorithmName.SHA256, 32);
            var stored = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
            var server = HMACSHA256.HashData(salted, "Server Key"u8);
            var verifier = $"SCRAM-SHA-256$4096:{Convert.ToBase64String(salt)}${Convert.ToBase64String(stored)}:{Convert.ToBase64String(server)}";
            await ExecuteAsync(cluster, $"CREATE ROLE {Quote(role.Username!)} LOGIN PASSWORD '{verifier}'", token);
        }
    }

    private static async Task VerifyAsync(NpgsqlConnectionStringBuilder settings, Guid organization, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await using var verify = new NpgsqlCommand("SELECT organization_id FROM tenant_identity WHERE singleton", connection);
        if (await verify.ExecuteScalarAsync(token) is not Guid id || id != organization)
            throw new InvalidOperationException("The tenant database identity could not be verified.");
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
