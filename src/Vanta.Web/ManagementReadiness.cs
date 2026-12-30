using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Vanta.Web;

internal sealed class ManagementReadiness([FromKeyedServices("management")] NpgsqlDataSource management) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = management.CreateCommand("""
                SELECT s.session_id, s.revoked_at, m.authorization_version, d.database_name, g.status
                FROM session s CROSS JOIN membership m CROSS JOIN organization_directory d CROSS JOIN github_link_registry g
                LIMIT 0
                """);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (NpgsqlException)
        {
            return HealthCheckResult.Unhealthy();
        }
    }
}
