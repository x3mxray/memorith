using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Memorith.Core.Ai;
using Memorith.Core.Catalog;
using Memorith.Core.Messages;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Memorith.Infrastructure.Catalog;

/// <summary>
/// What one catalog sync run did. <c>Skipped</c> is true when another process was already syncing this tenant,
/// so this run did nothing. <c>EmbeddingDeferred</c> counts products left un-embedded for the next run.
/// </summary>
public sealed record CatalogSyncResult(
    Guid TenantId,
    bool Skipped,
    int Created,
    int Updated,
    int Unchanged,
    int Failed,
    int Removed,
    int Embedded,
    int EmbeddingDeferred)
{
    public int Upserted => Created + Updated;

    internal static CatalogSyncResult SkippedFor(Guid tenantId) => new(tenantId, true, 0, 0, 0, 0, 0, 0, 0);
}

/// <summary>
/// One full catalog sync for a tenant (architecture §7, diagram 17):
/// <list type="number">
/// <item><b>Upsert.</b> Every record of the <see cref="ICatalogSource"/> is mapped (<see cref="CatalogFieldMapper"/>)
/// and upserted by <c>(tenant_id, sku)</c>. A product whose <c>content_hash</c> is unchanged is not written.
/// Each batch is one transaction holding the product changes and one <see cref="CatalogChanged"/> per created
/// or changed product (outbox). Bad records are counted and skipped.</item>
/// <item><b>Missing products</b> are kept or deactivated (<see cref="CatalogSyncOptions.MissingProducts"/>).</item>
/// <item><b>Embed.</b> Every product whose embedding text (<see cref="ProductEmbeddingText"/>) or embedding model
/// differs from its stored <c>product_embedding</c> is embedded in batches through the <see cref="AiRole.Embedding"/>
/// role. A product whose embedding is still current is never sent to the model. When the tenant's AI budget runs
/// out (<see cref="BudgetExceededException"/>) or the provider fails, the rest stay un-embedded for the next run
/// and the sync still succeeds.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>Runs for one tenant at a time per database: a session advisory lock makes a second concurrent run (another
/// pod, or the CLI during a scheduled run) skip instead of racing on the unique SKU index.</para>
/// <para>The connection may retry transient failures (Aspire's execution strategy), so each transactional attempt
/// runs in its own DI scope with a fresh context and outbox (architecture §6.3). A retry after an ambiguous commit
/// finds the products unchanged and publishes nothing twice.</para>
/// <para><see cref="CatalogChanged"/> is observability only: nothing rebuilds recommendations from it (ADR-0011).</para>
/// </remarks>
public sealed partial class CatalogSync(
    IServiceScopeFactory scopeFactory,
    ICatalogSource source,
    CatalogFieldMapper mapper,
    ProductEmbeddingText embeddingText,
    IAiRoleResolver ai,
    IOptions<CatalogSyncOptions> options,
    CatalogTelemetry telemetry,
    TimeProvider clock,
    ILogger<CatalogSync> logger)
{
    private const int MaxLoggedRecordErrors = 20;
    private const int EmbeddingScanPageSize = 500;

    /// <summary>Runs a sync for the tenant named <paramref name="tenantName"/> (<c>tenant.name</c>).</summary>
    /// <exception cref="InvalidOperationException">No tenant has that name.</exception>
    public async Task<CatalogSyncResult> SyncAsync(string tenantName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantName);

        Guid tenantId;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            tenantId = await db.Tenants.Where(t => t.Name == tenantName).Select(t => t.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        return tenantId == Guid.Empty
            ? throw new InvalidOperationException($"No tenant is named '{tenantName}'. Create it first (e.g. `Memorith.Workers create-api-key --tenant {tenantName} ...`).")
            : await SyncAsync(tenantId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs a full sync of the configured source into <paramref name="tenantId"/>'s catalog.</summary>
    public async Task<CatalogSyncResult> SyncAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("Tenant id must not be empty.", nameof(tenantId));
        }

        using var activity = CatalogTelemetry.ActivitySource.StartActivity("catalog.sync");
        activity?.SetTag("memorith.tenant_id", tenantId);
        activity?.SetTag("memorith.catalog.source", source.Name);
        var started = Stopwatch.GetTimestamp();
        var tenantTag = CatalogTelemetry.Tenant(tenantId);

        await using var syncLock = await TryLockAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (syncLock is null)
        {
            LogAlreadyRunning(logger, tenantId);
            activity?.SetTag("memorith.catalog.skipped", true);
            return CatalogSyncResult.SkippedFor(tenantId);
        }

        try
        {
            var upsert = await UpsertAllAsync(tenantId, cancellationToken).ConfigureAwait(false);
            telemetry.Upserted.Add(upsert.Created, tenantTag, new("change", "created"));
            telemetry.Upserted.Add(upsert.Updated, tenantTag, new("change", "updated"));
            telemetry.Unchanged.Add(upsert.Unchanged, tenantTag);
            telemetry.Failed.Add(upsert.Failed, tenantTag);

            var removed = 0;
            if (options.Value.MissingProducts == MissingProductPolicy.Deactivate)
            {
                if (upsert.Unidentified > 0)
                {
                    LogDeactivationSkipped(logger, tenantId, upsert.Unidentified);
                }
                else
                {
                    removed = await RemoveMissingAsync(tenantId, upsert.Seen, cancellationToken).ConfigureAwait(false);
                    telemetry.Removed.Add(removed, tenantTag);
                }
            }

            var (embedded, deferred) = await EmbedAsync(tenantId, activity, cancellationToken).ConfigureAwait(false);
            telemetry.Embedded.Add(embedded, tenantTag);
            telemetry.EmbeddingDeferred.Add(deferred, tenantTag);

            var result = new CatalogSyncResult(tenantId, false, upsert.Created, upsert.Updated, upsert.Unchanged, upsert.Failed, removed, embedded, deferred);
            activity?.SetTag("memorith.catalog.created", result.Created);
            activity?.SetTag("memorith.catalog.updated", result.Updated);
            activity?.SetTag("memorith.catalog.unchanged", result.Unchanged);
            activity?.SetTag("memorith.catalog.failed", result.Failed);
            activity?.SetTag("memorith.catalog.removed", result.Removed);
            activity?.SetTag("memorith.catalog.embedded", result.Embedded);
            activity?.SetTag("memorith.catalog.embedding_deferred", result.EmbeddingDeferred);
            LogCompleted(logger, tenantId, result.Created, result.Updated, result.Unchanged, result.Failed, result.Removed, result.Embedded, result.EmbeddingDeferred);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
        finally
        {
            telemetry.Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tenantTag);
        }
    }

    private async Task<UpsertTotals> UpsertAllAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var totals = new UpsertTotals();
        var batchSize = Math.Max(1, options.Value.BatchSize);
        var batch = new List<ProductData>(batchSize);
        await foreach (var mapped in mapper.MapAsync(source, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (mapped.Product is not { } product)
            {
                totals.Failed++;
                if (mapped.Sku is { } failedSku)
                {
                    // Known product, bad record: it is not "missing", so it is never deactivated for this.
                    totals.Seen.Add(failedSku);
                }
                else
                {
                    totals.Unidentified++;
                }

                LogRecordFailed(totals.Failed, mapped.Location, mapped.Sku, string.Join("; ", mapped.Errors));
                continue;
            }

            if (!totals.Seen.Add(product.Sku))
            {
                totals.Failed++;
                LogRecordFailed(totals.Failed, mapped.Location, product.Sku, "duplicate SKU in this sync; the first record wins");
                continue;
            }

            batch.Add(product);
            if (batch.Count >= batchSize)
            {
                totals.Add(await UpsertBatchAsync(tenantId, batch, cancellationToken).ConfigureAwait(false));
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            totals.Add(await UpsertBatchAsync(tenantId, batch, cancellationToken).ConfigureAwait(false));
        }

        return totals;
    }

    private Task<(int Created, int Updated, int Unchanged)> UpsertBatchAsync(Guid tenantId, IReadOnlyList<ProductData> batch, CancellationToken cancellationToken) =>
        RetryAsync(ct => UpsertAttemptAsync(tenantId, batch, ct), cancellationToken);

    private async Task<(int Created, int Updated, int Unchanged)> UpsertAttemptAsync(Guid tenantId, IReadOnlyList<ProductData> batch, CancellationToken cancellationToken)
    {
        await using var scope = CreateTenantScope(tenantId);
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemorithDbContext>();
        var publisher = services.GetRequiredService<IMessagePublisher>();
        await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var skus = batch.Select(p => p.Sku).ToList();
        var existing = await db.Products
            .Where(p => skus.Contains(p.Sku))
            .ToDictionaryAsync(p => p.Sku, StringComparer.Ordinal, cancellationToken)
            .ConfigureAwait(false);

        var now = clock.GetUtcNow();
        int created = 0, updated = 0, unchanged = 0;
        foreach (var data in batch)
        {
            Product product;
            if (existing.TryGetValue(data.Sku, out var current))
            {
                if (!current.Apply(source.Name, data, now))
                {
                    unchanged++;
                    continue;
                }

                product = current;
                updated++;
            }
            else
            {
                product = new Product(Guid.CreateVersion7(now), tenantId, source.Name, data, now);
                db.Products.Add(product);
                created++;
            }

            await publisher.PublishAsync(new CatalogChanged(tenantId, product.Id, product.Sku, CatalogChangeKind.Upserted, now)).ConfigureAwait(false);
        }

        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        return (created, updated, unchanged);
    }

    private async Task<int> RemoveMissingAsync(Guid tenantId, HashSet<string> seen, CancellationToken cancellationToken)
    {
        List<Guid> missing;
        await using (var scope = CreateTenantScope(tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
            var stored = await db.Products
                .AsNoTracking()
                .Where(p => p.Source == source.Name && p.RemovedAt == null)
                .Select(p => new { p.Id, p.Sku })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            missing = [.. stored.Where(p => !seen.Contains(p.Sku)).Select(p => p.Id)];
        }

        var removed = 0;
        foreach (var chunk in missing.Chunk(Math.Max(1, options.Value.BatchSize)))
        {
            removed += await RetryAsync(ct => RemoveAttemptAsync(tenantId, chunk, ct), cancellationToken).ConfigureAwait(false);
        }

        return removed;
    }

    private async Task<int> RemoveAttemptAsync(Guid tenantId, Guid[] ids, CancellationToken cancellationToken)
    {
        await using var scope = CreateTenantScope(tenantId);
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemorithDbContext>();
        var publisher = services.GetRequiredService<IMessagePublisher>();
        await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var products = await db.Products.Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var removed = 0;
        foreach (var product in products)
        {
            if (product.MarkRemoved(now))
            {
                removed++;
                await publisher.PublishAsync(new CatalogChanged(tenantId, product.Id, product.Sku, CatalogChangeKind.Removed, now)).ConfigureAwait(false);
            }
        }

        await services.GetRequiredService<IUnitOfWork>().CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    /// <summary>
    /// Scans the tenant's products (not removed) in SKU order and embeds those whose stored embedding is missing
    /// or was made from another text or model. Returns how many were embedded and how many were left for later.
    /// </summary>
    private async Task<(int Embedded, int Deferred)> EmbedAsync(Guid tenantId, Activity? activity, CancellationToken cancellationToken)
    {
        var model = ai.Describe(AiRole.Embedding).Model;
        var batchSize = Math.Max(1, options.Value.EmbeddingBatchSize);
        var pending = new List<PendingEmbedding>(batchSize);
        int embedded = 0, deferred = 0;
        var stopped = false;
        string? lastSku = null;

        while (true)
        {
            var page = await LoadEmbeddingPageAsync(tenantId, lastSku, cancellationToken).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            lastSku = page[^1].Product.Sku;
            foreach (var row in page)
            {
                var text = embeddingText.Build(row.Product);
                if (text.Length == 0)
                {
                    continue; // nothing to embed (no listed field has a value)
                }

                var hash = ProductEmbeddingText.Hash(text);
                if (row.Model == model && row.TextHash == hash && row.Dims == ProductEmbedding.EmbeddingDimensions)
                {
                    continue;
                }

                if (stopped)
                {
                    deferred++;
                    continue;
                }

                pending.Add(new PendingEmbedding(row.Product.Id, text, hash));
                if (pending.Count >= batchSize)
                {
                    (stopped, var done) = await EmbedBatchAsync(tenantId, model, pending, activity, cancellationToken).ConfigureAwait(false);
                    embedded += done;
                    deferred += pending.Count - done;
                    pending.Clear();
                }
            }
        }

        if (pending.Count > 0 && !stopped)
        {
            var (_, done) = await EmbedBatchAsync(tenantId, model, pending, activity, cancellationToken).ConfigureAwait(false);
            embedded += done;
            deferred += pending.Count - done;
        }

        return (embedded, deferred);
    }

    private async Task<List<EmbeddingRow>> LoadEmbeddingPageAsync(Guid tenantId, string? afterSku, CancellationToken cancellationToken)
    {
        await using var scope = CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var products = db.Products.AsNoTracking().Where(p => p.RemovedAt == null);
        if (afterSku is not null)
        {
            products = products.Where(p => string.Compare(p.Sku, afterSku) > 0);
        }

        return await (
                from p in products
                join e in db.ProductEmbeddings on p.Id equals e.ProductId into embeddings
                from e in embeddings.DefaultIfEmpty()
                orderby p.Sku
                select new EmbeddingRow(p, e == null ? null : e.Model, e == null ? null : e.TextHash, e == null ? 0 : e.Dims))
            .Take(EmbeddingScanPageSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Embeds one batch and stores the vectors. Returns whether embedding must stop for this run, and how many were stored.</summary>
    private async Task<(bool Stop, int Embedded)> EmbedBatchAsync(
        Guid tenantId, string model, List<PendingEmbedding> pending, Activity? activity, CancellationToken cancellationToken)
    {
        GeneratedEmbeddings<Embedding<float>> vectors;
        try
        {
            var generator = ai.GetEmbeddingGenerator(AiRole.Embedding);
            using (AiCallContext.Begin(tenantId.ToString()))
            {
                vectors = await generator.GenerateAsync([.. pending.Select(p => p.Text)], cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (vectors.Count != pending.Count)
            {
                throw new InvalidOperationException($"The Embedding role returned {vectors.Count} vectors for {pending.Count} texts.");
            }
        }
        catch (BudgetExceededException ex)
        {
            LogBudgetExceeded(logger, ex, tenantId);
            activity?.AddEvent(new ActivityEvent("catalog.embedding.budget_exceeded"));
            return (true, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The products are stored; their embeddings are retried by the next run rather than failing this one.
            LogEmbeddingFailed(logger, ex, tenantId);
            activity?.AddEvent(new ActivityEvent("catalog.embedding.failed"));
            return (true, 0);
        }

        var saved = await RetryAsync(ct => SaveEmbeddingsAsync(tenantId, model, pending, vectors, ct), cancellationToken).ConfigureAwait(false);
        return (false, saved);
    }

    private async Task<int> SaveEmbeddingsAsync(
        Guid tenantId, string model, List<PendingEmbedding> pending, GeneratedEmbeddings<Embedding<float>> vectors, CancellationToken cancellationToken)
    {
        await using var scope = CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();
        var ids = pending.Select(p => p.ProductId).ToList();
        var existing = await db.ProductEmbeddings
            .Where(e => ids.Contains(e.ProductId))
            .ToDictionaryAsync(e => e.ProductId, cancellationToken)
            .ConfigureAwait(false);

        var now = clock.GetUtcNow();
        for (var i = 0; i < pending.Count; i++)
        {
            var item = pending[i];
            var vector = vectors[i].Vector;
            if (existing.TryGetValue(item.ProductId, out var current))
            {
                current.Update(model, vector, item.TextHash, now);
            }
            else
            {
                db.ProductEmbeddings.Add(new ProductEmbedding(item.ProductId, tenantId, model, vector, item.TextHash, now));
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return pending.Count;
    }

    private AsyncServiceScope CreateTenantScope(Guid tenantId)
    {
        var scope = scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(tenantId);
        return scope;
    }

    /// <summary>
    /// Runs <paramref name="attempt"/> under the database execution strategy (retries on transient failures).
    /// The strategy belongs to a context that must outlive the call; each attempt creates its own scope.
    /// </summary>
    private async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> attempt, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var strategy = scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(attempt, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes the tenant's catalog-sync advisory lock on a dedicated connection, or returns null when it is held.</summary>
    private async Task<SyncLock?> TryLockAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        // A scope of its own whose context connection stays open for the whole run; the work uses other scopes.
        var scope = scopeFactory.CreateAsyncScope();
        try
        {
            var connection = (NpgsqlConnection)scope.ServiceProvider.GetRequiredService<MemorithDbContext>().Database.GetDbConnection();
            var key = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"memorith:catalog-sync:{tenantId:N}")), 0);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
            command.Parameters.AddWithValue("key", key);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
            {
                return new SyncLock(scope, connection, key);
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

    private void LogRecordFailed(int failedSoFar, string location, string? sku, string errors)
    {
        if (failedSoFar <= MaxLoggedRecordErrors)
        {
            LogRecordSkipped(logger, location, sku, errors);
        }
        else if (failedSoFar == MaxLoggedRecordErrors + 1)
        {
            LogMoreRecordsSkipped(logger, MaxLoggedRecordErrors);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Catalog sync for tenant {TenantId} is already running elsewhere; skipped")]
    private static partial void LogAlreadyRunning(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Catalog record {Location} (sku {Sku}) skipped: {Errors}")]
    private static partial void LogRecordSkipped(ILogger logger, string location, string? sku, string errors);

    [LoggerMessage(Level = LogLevel.Warning, Message = "More than {Count} catalog records skipped; further ones are counted but not logged")]
    private static partial void LogMoreRecordsSkipped(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Catalog sync for tenant {TenantId}: {Count} records could not be identified, so no missing products are deactivated this run")]
    private static partial void LogDeactivationSkipped(ILogger logger, Guid tenantId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "AI budget exceeded for tenant {TenantId}; the remaining products are embedded by a later sync")]
    private static partial void LogBudgetExceeded(ILogger logger, Exception exception, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Embedding products for tenant {TenantId} failed; the remaining products are embedded by a later sync")]
    private static partial void LogEmbeddingFailed(ILogger logger, Exception exception, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Catalog sync for tenant {TenantId}: {Created} created, {Updated} updated, {Unchanged} unchanged, {Failed} failed, {Removed} removed, {Embedded} embedded, {Deferred} left to embed")]
    private static partial void LogCompleted(ILogger logger, Guid tenantId, int created, int updated, int unchanged, int failed, int removed, int embedded, int deferred);

    private sealed record PendingEmbedding(Guid ProductId, string Text, string TextHash);

    private sealed record EmbeddingRow(Product Product, string? Model, string? TextHash, int Dims);

    private sealed class UpsertTotals
    {
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public int Created { get; set; }

        public int Updated { get; set; }

        public int Unchanged { get; set; }

        public int Failed { get; set; }

        /// <summary>Failed records without a SKU: they might be any stored product.</summary>
        public int Unidentified { get; set; }

        public void Add((int Created, int Updated, int Unchanged) batch)
        {
            Created += batch.Created;
            Updated += batch.Updated;
            Unchanged += batch.Unchanged;
        }
    }

    /// <summary>Holds the advisory lock until disposed; unlocks explicitly so a pooled connection never keeps it.</summary>
    private sealed class SyncLock(AsyncServiceScope scope, NpgsqlConnection connection, long key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
                command.Parameters.AddWithValue("key", key);
                await command.ExecuteScalarAsync().ConfigureAwait(false);
            }
            finally
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
