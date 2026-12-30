using Npgsql;

namespace Vanta.Web;

internal sealed class TenantEndpoint;

internal sealed class WebTenant : IAsyncDisposable
{
    public NpgsqlDataSource Source => Database ?? throw new InvalidOperationException("The request does not have a tenant database.");
    public NpgsqlDataSource? Database { get; private set; }
    private bool ownsDatabase;

    public void Bind(NpgsqlDataSource source, bool owns)
    {
        Database = source;
        ownsDatabase = owns;
    }

    public ValueTask DisposeAsync() => ownsDatabase && Database is { } source ? source.DisposeAsync() : ValueTask.CompletedTask;
}
