using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Memorith.Core.Signals;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Memorith.Infrastructure.RecommendationData;

/// <summary>
/// What one recommendation-data run did for a tenant. <c>Skipped</c> is true when another process was already
/// computing this tenant, so this run did nothing.
/// </summary>
public sealed record RecommendationDataResult(Guid TenantId, bool Skipped, int CoPurchaseRows, int PopularScopes)
{
    internal static RecommendationDataResult SkippedFor(Guid tenantId) => new(tenantId, true, 0, 0);
}

/// <summary>
/// The batch jobs behind the co-purchase and popular-items candidates (architecture §4.5, §5.2–5.3). For one
/// tenant, a run recomputes from signals, in set-based SQL (<see cref="RecommendationDataSql"/>):
/// <list type="number">
/// <item><b><c>co_purchase</c></b> from ORDER signals in <see cref="CoPurchaseJobOptions.Lookback"/>.</item>
/// <item><b><c>popular_items</c></b> from ORDER lines, ADDs and VIEWs in <see cref="PopularItemsJobOptions.Lookback"/>,
/// weighted and time-decayed, globally and per category, active catalog products only.</item>
/// </list>
/// Each table is replaced for the tenant in one transaction (delete, then insert), so a rerun over the same
/// signals at the same time gives the same rows, and readers never see a half-written table. No LLM is involved,
/// and nothing here touches per-guest recommendations (ADR-0011).
/// </summary>
/// <remarks>
/// <para>One run per tenant at a time per database: a session advisory lock makes a second concurrent run
/// (another pod, or the CLI during a scheduled run) skip.</para>
/// <para>Each transactional attempt runs in its own DI scope under the database execution strategy, so the code
/// works both where EF retries transient failures and where it doesn't (the Workers).</para>
/// </remarks>
public sealed partial class RecommendationDataJobs(
    IServiceScopeFactory scopeFactory,
    IOptions<RecommendationJobsOptions> options,
    RecommendationDataTelemetry telemetry,
    TimeProvider clock,
    ILogger<RecommendationDataJobs> logger)
{
    private static readonly string[] OrderKinds = [Kind(SignalKind.Order)];
    private static readonly string[] PopularKinds = [Kind(SignalKind.Order), Kind(SignalKind.Add), Kind(SignalKind.View)];

    /// <summary>
    /// Runs both jobs for every tenant in <see cref="RecommendationJobsOptions.Tenants"/>, or for all tenants when
    /// it is empty. A tenant that fails is logged and counted; the others still run.
    /// </summary>
    public async Task<IReadOnlyList<RecommendationDataResult>> RunAllAsync(CancellationToken cancellationToken = default)
    {
        var configured = options.Value.Tenants.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        List<(Guid Id, string Name)> tenants;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var query = db.Tenants.AsNoTracking();
            if (configured.Count > 0)
            {
                query = query.Where(t => configured.Contains(t.Name));
            }

            tenants = [.. (await query.OrderBy(t => t.Name).Select(t => new { t.Id, t.Name }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Select(t => (t.Id, t.Name))];
        }

        foreach (var missing in configured.Where(name => tenants.All(t => t.Name != name)))
        {
            LogUnknownTenant(logger, missing);
        }

        var results = new List<RecommendationDataResult>(tenants.Count);
        foreach (var (id, name) in tenants)
        {
            try
            {
                results.Add(await RunAsync(id, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogTenantFailed(logger, ex, name, id);
            }
        }

        return results;
    }

    /// <summary>Runs both jobs for the tenant named <paramref name="tenantName"/> (<c>tenant.name</c>).</summary>
    /// <exception cref="InvalidOperationException">No tenant has that name.</exception>
    public async Task<RecommendationDataResult> RunAsync(string tenantName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantName);

        Guid tenantId;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            tenantId = await db.Tenants.Where(t => t.Name == tenantName).Select(t => t.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        return tenantId == Guid.Empty
            ? throw new InvalidOperationException($"No tenant is named '{tenantName}'.")
            : await RunAsync(tenantId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs both jobs for <paramref name="tenantId"/>.</summary>
    public async Task<RecommendationDataResult> RunAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("Tenant id must not be empty.", nameof(tenantId));
        }

        using var activity = RecommendationDataTelemetry.ActivitySource.StartActivity("reco_data.run");
        activity?.SetTag("memorith.tenant_id", tenantId);
        var tenantTag = RecommendationDataTelemetry.Tenant(tenantId);

        await using var runLock = await TenantLock.TryAcquireAsync(scopeFactory, $"memorith:reco-data:{tenantId:N}", cancellationToken).ConfigureAwait(false);
        if (runLock is null)
        {
            LogAlreadyRunning(logger, tenantId);
            activity?.SetTag("memorith.reco_data.skipped", true);
            telemetry.Runs.Add(1, tenantTag, new("outcome", "skipped"));
            return RecommendationDataResult.SkippedFor(tenantId);
        }

        try
        {
            var now = clock.GetUtcNow();
            var coPurchaseRows = await TimedAsync("co_purchase", tenantId, ct => ComputeCoPurchaseAsync(tenantId, now, ct), cancellationToken).ConfigureAwait(false);
            telemetry.CoPurchaseRows.Add(coPurchaseRows, tenantTag);

            var popularScopes = await TimedAsync("popular_items", tenantId, ct => ComputePopularItemsAsync(tenantId, now, ct), cancellationToken).ConfigureAwait(false);
            telemetry.PopularScopes.Add(popularScopes, tenantTag);

            activity?.SetTag("memorith.reco_data.co_purchase_rows", coPurchaseRows);
            activity?.SetTag("memorith.reco_data.popular_scopes", popularScopes);
            telemetry.Runs.Add(1, tenantTag, new("outcome", "completed"));
            LogCompleted(logger, tenantId, coPurchaseRows, popularScopes);
            return new RecommendationDataResult(tenantId, false, coPurchaseRows, popularScopes);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            telemetry.Runs.Add(1, tenantTag, new("outcome", "failed"));
            throw;
        }
    }

    private Task<int> ComputeCoPurchaseAsync(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = options.Value.CoPurchase;
        return ReplaceAsync(
            tenantId,
            RecommendationDataSql.DeleteCoPurchase,
            RecommendationDataSql.InsertCoPurchase,
            () =>
            [
                .. Common(tenantId, now, now - settings.Lookback, OrderKinds),
                Int("max_basket", Math.Max(2, settings.MaxBasketSize)),
                Int("min_support", Math.Max(1, settings.MinSupport)),
                Int("max_neighbours", Math.Max(1, settings.MaxNeighbours)),
            ],
            cancellationToken);
    }

    private Task<int> ComputePopularItemsAsync(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = options.Value.Popular;
        return ReplaceAsync(
            tenantId,
            RecommendationDataSql.DeletePopularItems,
            RecommendationDataSql.InsertPopularItems,
            () =>
            [
                .. Common(tenantId, now, now - settings.Lookback, PopularKinds),
                new NpgsqlParameter("order_weight", NpgsqlDbType.Double) { Value = settings.OrderWeight },
                new NpgsqlParameter("add_weight", NpgsqlDbType.Double) { Value = settings.AddWeight },
                new NpgsqlParameter("view_weight", NpgsqlDbType.Double) { Value = settings.ViewWeight },
                new NpgsqlParameter("half_life_seconds", NpgsqlDbType.Double) { Value = settings.HalfLife.TotalSeconds },
                Int("max_items", Math.Max(1, settings.MaxItems)),
            ],
            cancellationToken);
    }

    private static NpgsqlParameter Int(string name, int value) => new(name, NpgsqlDbType.Integer) { Value = value };

    private static NpgsqlParameter[] Common(Guid tenantId, DateTimeOffset now, DateTimeOffset since, string[] kinds) =>
    [
        new("tenant", NpgsqlDbType.Uuid) { Value = tenantId },
        new("now", NpgsqlDbType.TimestampTz) { Value = now.ToUniversalTime() },
        new("since", NpgsqlDbType.TimestampTz) { Value = since.ToUniversalTime() },
        new("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = kinds },
    ];

    /// <summary>
    /// Deletes and re-inserts the tenant's rows of one table in one transaction and returns the inserted count.
    /// Parameters are built per statement (a parameter belongs to one command).
    /// </summary>
    private async Task<int> ReplaceAsync(
        Guid tenantId, string deleteSql, string insertSql, Func<NpgsqlParameter[]> parameters, CancellationToken cancellationToken)
    {
        await using var strategyScope = scopeFactory.CreateAsyncScope();
        var strategy = strategyScope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
            async ct =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(tenantId);
                var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
                await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlRawAsync(deleteSql, [new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = tenantId }], ct).ConfigureAwait(false);
                var inserted = await db.Database.ExecuteSqlRawAsync(insertSql, parameters(), ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return inserted;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> TimedAsync(string job, Guid tenantId, Func<CancellationToken, Task<int>> run, CancellationToken cancellationToken)
    {
        using var activity = RecommendationDataTelemetry.ActivitySource.StartActivity($"reco_data.{job}");
        activity?.SetTag("memorith.tenant_id", tenantId);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var rows = await run(cancellationToken).ConfigureAwait(false);
            activity?.SetTag("memorith.reco_data.rows", rows);
            return rows;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
        finally
        {
            telemetry.Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, RecommendationDataTelemetry.Tenant(tenantId), new("job", job));
        }
    }

    private static string Kind(SignalKind kind) => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(kind.ToString());

    [LoggerMessage(Level = LogLevel.Information, Message = "Recommendation data for tenant {TenantId} is already being computed elsewhere; skipped")]
    private static partial void LogAlreadyRunning(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Recommendation data for tenant {TenantId}: {CoPurchaseRows} co-purchase rows, {PopularScopes} popular-items lists")]
    private static partial void LogCompleted(ILogger logger, Guid tenantId, int coPurchaseRows, int popularScopes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recommendation:Jobs:Tenants names '{Tenant}', but no tenant has that name")]
    private static partial void LogUnknownTenant(ILogger logger, string tenant);

    [LoggerMessage(Level = LogLevel.Error, Message = "Computing recommendation data for tenant '{Tenant}' ({TenantId}) failed; retrying at the next interval")]
    private static partial void LogTenantFailed(ILogger logger, Exception exception, string tenant, Guid tenantId);

    /// <summary>A session advisory lock held on a dedicated connection until disposed.</summary>
    private sealed class TenantLock : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope;
        private readonly NpgsqlConnection _connection;
        private readonly long _key;

        private TenantLock(AsyncServiceScope scope, NpgsqlConnection connection, long key)
        {
            _scope = scope;
            _connection = connection;
            _key = key;
        }

        /// <summary>Takes the lock named <paramref name="name"/>, or returns null when another session holds it.</summary>
        public static async Task<TenantLock?> TryAcquireAsync(IServiceScopeFactory scopeFactory, string name, CancellationToken cancellationToken)
        {
            var scope = scopeFactory.CreateAsyncScope();
            try
            {
                var connection = (NpgsqlConnection)scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.GetDbConnection();
                var key = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
                command.Parameters.AddWithValue("key", key);
                if ((bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
                {
                    return new TenantLock(scope, connection, key);
                }
            }
            catch
            {
                await scope.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            await scope.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        /// <summary>Unlocks explicitly, so a pooled connection never keeps the lock.</summary>
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", _connection);
                command.Parameters.AddWithValue("key", _key);
                await command.ExecuteScalarAsync().ConfigureAwait(false);
            }
            finally
            {
                await _scope.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
