using Npgsql;

namespace Memorith.Infrastructure.Caching;

/// <summary>
/// The Npgsql data source used by the Postgres L2. Its own pool, separate from the EF Core context, and
/// created on first use so a process that never touches the cache needs no connection string.
/// </summary>
internal sealed class PostgresCacheDataSource : IAsyncDisposable, IDisposable
{
    private readonly Lazy<NpgsqlDataSource> _dataSource;

    public PostgresCacheDataSource(Func<string> connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        _dataSource = new Lazy<NpgsqlDataSource>(() =>
        {
            var builder = new NpgsqlDataSourceBuilder(connectionString());
            builder.ConnectionStringBuilder.ApplicationName ??= "memorith-cache";
            return builder.Build();
        });
    }

    public NpgsqlDataSource DataSource => _dataSource.Value;

    public void Dispose()
    {
        if (_dataSource.IsValueCreated)
        {
            _dataSource.Value.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource.IsValueCreated)
        {
            await _dataSource.Value.DisposeAsync().ConfigureAwait(false);
        }
    }
}
