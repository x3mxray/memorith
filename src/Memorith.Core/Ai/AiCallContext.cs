namespace Memorith.Core.Ai;

/// <summary>
/// Ambient context for model calls: which tenant pays, and optionally a role tag that overrides the
/// resolved role in telemetry (e.g. the admin playground runs the extraction pipeline but its calls
/// are reported as <see cref="AiRole.Playground"/>). Flows with the async call chain.
/// </summary>
/// <example>
/// <code>
/// using (AiCallContext.Begin(tenantId))
/// {
///     await resolver.GetChatClient(AiRole.Extraction).GetResponseAsync(messages, cancellationToken: ct);
/// }
/// </code>
/// </example>
public sealed class AiCallContext
{
    private static readonly AsyncLocal<AiCallContext?> CurrentContext = new();

    private AiCallContext(string tenantId, AiRole? roleTag)
    {
        TenantId = tenantId;
        RoleTag = roleTag;
    }

    /// <summary>The current context, or <see langword="null"/> outside any tenant scope.</summary>
    public static AiCallContext? Current => CurrentContext.Value;

    /// <summary>The tenant the call is made for and billed to.</summary>
    public string TenantId { get; }

    /// <summary>When set, telemetry reports this role instead of the resolved one.</summary>
    public AiRole? RoleTag { get; }

    /// <summary>
    /// Starts a scope in which model calls are attributed to <paramref name="tenantId"/>.
    /// Dispose the result to restore the previous context.
    /// </summary>
    public static IDisposable Begin(string tenantId, AiRole? roleTag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var previous = CurrentContext.Value;
        CurrentContext.Value = new AiCallContext(tenantId, roleTag);
        return new Scope(previous);
    }

    private sealed class Scope(AiCallContext? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            CurrentContext.Value = previous;
            _disposed = true;
        }
    }
}
