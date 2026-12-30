using Npgsql;

namespace Vanta.Persistence;

public sealed class TenantDirectory(OrganizationStore organizations, Sc02AccessStore access, string? credentialDirectory, bool development = false)
{
    public async Task<NpgsqlDataSource?> OpenAsync(Guid organizationId, bool worker, CancellationToken token)
    {
        if (credentialDirectory is null
            || await organizations.ReadReadyConnectionAsync(organizationId, worker, token) is not { } entry)
            return null;
        var role = "vanta_" + organizationId.ToString("N") + (worker ? "_worker" : "_web");
        if (entry.Credential != role)
            return null;
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(await File.ReadAllTextAsync(Path.Combine(credentialDirectory, role), token));
            if (settings.Database != entry.Database || settings.Username != role || settings.Host != entry.Endpoint)
                return null;
            return access.CreateBoundTenantDataSource(organizationId, settings.ConnectionString, development);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
