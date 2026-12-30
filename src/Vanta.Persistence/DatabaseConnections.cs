using Npgsql;

namespace Vanta.Persistence;

public static class DatabaseConnections
{
    internal static NpgsqlConnectionStringBuilder Settings(string? connectionString, bool development)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("A PostgreSQL connection string is required.");
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if (!development)
        {
            if (settings.SslMode != SslMode.VerifyFull || string.IsNullOrWhiteSpace(settings.Host)
                || settings.Host.Split(',').Any(host => host.Trim().StartsWith('@') || host.Contains('/') || host.Contains('\\')))
                throw new InvalidOperationException("PostgreSQL requires an explicit network host and SSL Mode=VerifyFull.");
            // Npgsql otherwise prefers GSS encryption when available. Require the TLS identity check.
            settings.GssEncryptionMode = GssEncryptionMode.Disable;
        }
        return settings;
    }

    public static NpgsqlDataSource OpenManagement(string? connectionString, bool development, string? recoveryGeneration)
    {
        var builder = new NpgsqlDataSourceBuilder(Settings(connectionString, development).ConnectionString);
        if (development && string.IsNullOrEmpty(recoveryGeneration))
            return builder.Build();

        if (!Guid.TryParse(recoveryGeneration, out var expected) || expected == Guid.Empty)
            throw new InvalidOperationException("Vanta:RecoveryGeneration must be a non-empty GUID.");

        return builder.UsePhysicalConnectionInitializer(
            _ => throw new NotSupportedException("Management connections must be opened asynchronously."),
            async connection =>
            {
                await using var verify = new NpgsqlCommand(
                    "SELECT generation FROM management_recovery_generation WHERE singleton", connection);
                if (await verify.ExecuteScalarAsync() is not Guid actual || actual != expected)
                    throw new InvalidOperationException("The management database has not been cleared for this recovery generation.");
            }).Build();
    }
}
