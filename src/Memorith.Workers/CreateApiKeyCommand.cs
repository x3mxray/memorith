using Memorith.Core.Access;
using Memorith.Core.Tenancy;
using Memorith.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Memorith.Workers;

/// <summary>
/// <c>create-api-key --tenant &lt;name&gt; --name &lt;client&gt; [--scope &lt;scope&gt;]...</c>: creates an API client
/// for the tenant (creating the tenant if no tenant has that name) and prints the key once. Only the key's
/// hash is stored. Meant for development and first setup; the Admin panel takes this over later.
/// </summary>
internal static partial class CreateApiKeyCommand
{
    public const string Name = "create-api-key";

    public static async Task<int> RunAsync(IHost host, string[] args)
    {
        using (host)
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Memorith.Workers.CreateApiKey");
            if (!TryParse(args, out var tenantName, out var clientName, out var scopes, out var error))
            {
                await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
                await Console.Error.WriteLineAsync(
                    $"Usage: {Name} --tenant <name> --name <client> [--scope <scope>]... (scopes: {string.Join(", ", ApiScopes.All)}; default: all but {ApiScopes.GuestsErase})").ConfigureAwait(false);
                return 2;
            }

            try
            {
                var created = await CreateAsync(host.Services, tenantName, clientName, scopes, TimeProvider.System.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
                LogCreated(logger, created.Client.Id, created.Client.TenantId, created.Client.KeyPrefix);
                await Console.Out.WriteLineAsync($"tenant_id: {created.Client.TenantId}").ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"client_id: {created.Client.Id}").ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"scopes:    {string.Join(' ', created.Client.Scopes)}").ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"api_key:   {created.Key}").ConfigureAwait(false);
                await Console.Out.WriteLineAsync("Store the key now; it cannot be shown again.").ConfigureAwait(false);
                return 0;
            }
#pragma warning disable CA1031 // Any failure must become a non-zero exit code.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex);
                return 1;
            }
        }
    }

    /// <summary>Creates the client (and the tenant when needed); returns the plain key, which is not stored.</summary>
    public static async Task<(ApiClient Client, string Key)> CreateAsync(
        IServiceProvider services, string tenantName, string clientName, IReadOnlyList<string> scopes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemorithDbContext>();

        // Tenant is not tenant-owned, so no filter applies; the scope's tenant is set once it is known.
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Name == tenantName, cancellationToken).ConfigureAwait(false);
        if (tenant is null)
        {
            tenant = new Tenant(Guid.CreateVersion7(now), tenantName, now);
            db.Tenants.Add(tenant);
        }

        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(tenant.Id);
        var key = ApiKeys.Generate();
        var client = new ApiClient(Guid.CreateVersion7(now), tenant.Id, clientName, ApiKeys.Hash(key), ApiKeys.DisplayPrefix(key), scopes, now);
        db.ApiClients.Add(client);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (client, key);
    }

    internal static bool TryParse(string[] args, out string tenant, out string client, out IReadOnlyList<string> scopes, out string error)
    {
        tenant = client = error = string.Empty;
        var scopeList = new List<string>();
        scopes = scopeList;
        for (var i = 1; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--tenant" when value is not null:
                    tenant = value;
                    i++;
                    break;
                case "--name" when value is not null:
                    client = value;
                    i++;
                    break;
                case "--scope" when value is not null:
                    scopeList.Add(value);
                    i++;
                    break;
                default:
                    error = $"Unexpected argument '{args[i]}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(client))
        {
            error = "--tenant and --name are required.";
            return false;
        }

        var unknown = scopeList.FirstOrDefault(s => !ApiScopes.IsKnown(s));
        if (unknown is not null)
        {
            error = $"Unknown scope '{unknown}'.";
            return false;
        }

        if (scopeList.Count == 0)
        {
            scopeList.AddRange(ApiScopes.Default);
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created API client {ClientId} for tenant {TenantId} (key {KeyPrefix}...)")]
    private static partial void LogCreated(ILogger logger, Guid clientId, Guid tenantId, string keyPrefix);

    [LoggerMessage(Level = LogLevel.Error, Message = "Creating the API key failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
