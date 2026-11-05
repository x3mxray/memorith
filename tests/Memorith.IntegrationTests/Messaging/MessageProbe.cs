using System.Collections.Concurrent;
using System.Diagnostics;
using Memorith.Core.Messages;
using Memorith.Core.Tenancy;

namespace Memorith.IntegrationTests.Messaging;

/// <summary>A test message for one guest. A message with a <see cref="Gate"/> blocks until the gate opens.</summary>
public sealed record ProbeMessage(Guid TenantId, Guid GuestId, int Sequence, string? Gate = null) : IGuestMessage;

/// <summary>One handled <see cref="ProbeMessage"/>, with monotonic timestamps.</summary>
public sealed record ProbeRun(Guid GuestId, int Sequence, Guid? TenantSeen, long StartedAt, long FinishedAt);

/// <summary>
/// Records what the test handlers saw. One instance per test host (registered as a singleton), so
/// concurrent tests never see each other's messages.
/// </summary>
public sealed class MessageProbe
{
    private readonly ConcurrentQueue<ProbeRun> _runs = new();
    private readonly ConcurrentQueue<(SignalReceived Message, Guid? TenantSeen)> _signals = new();
    private readonly ConcurrentQueue<(Guid GuestId, int Sequence)> _started = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new();
    private readonly ConcurrentDictionary<Guid, int> _inFlight = new();
    private readonly ConcurrentDictionary<Guid, int> _maxInFlight = new();
    private readonly SemaphoreSlim _changed = new(0);

    public IReadOnlyList<ProbeRun> Runs => [.. _runs];

    public IReadOnlyList<(SignalReceived Message, Guid? TenantSeen)> Signals => [.. _signals];

    public int MaxConcurrency(Guid guestId) => _maxInFlight.GetValueOrDefault(guestId);

    public bool HasStarted(Guid guestId, int sequence) => _started.Contains((guestId, sequence));

    public void Open(string gate) => GateFor(gate).TrySetResult();

    public async Task RunAsync(ProbeMessage message, Guid? tenantSeen, CancellationToken cancellationToken)
    {
        var inFlight = _inFlight.AddOrUpdate(message.GuestId, 1, (_, n) => n + 1);
        _maxInFlight.AddOrUpdate(message.GuestId, inFlight, (_, max) => Math.Max(max, inFlight));
        var startedAt = Stopwatch.GetTimestamp();
        _started.Enqueue((message.GuestId, message.Sequence));
        Signal();
        try
        {
            if (message.Gate is { } gate)
            {
                await GateFor(gate).Task.WaitAsync(cancellationToken);
            }
        }
        finally
        {
            _inFlight.AddOrUpdate(message.GuestId, 0, (_, n) => n - 1);
        }

        _runs.Enqueue(new ProbeRun(message.GuestId, message.Sequence, tenantSeen, startedAt, Stopwatch.GetTimestamp()));
        Signal();
    }

    public void Record(SignalReceived message, Guid? tenantSeen)
    {
        _signals.Enqueue((message, tenantSeen));
        Signal();
    }

    /// <summary>Waits (event driven, no polling sleeps) until <paramref name="condition"/> holds.</summary>
    public async Task WaitUntilAsync(Func<MessageProbe, bool> condition, string what, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        while (!condition(this))
        {
            try
            {
                await _changed.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for: {what}");
            }
        }
    }

    private TaskCompletionSource GateFor(string gate) =>
        _gates.GetOrAdd(gate, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private void Signal() => _changed.Release();
}

public static class ProbeMessageHandler
{
    public static Task Handle(ProbeMessage message, MessageProbe probe, ITenantContext tenantContext, CancellationToken cancellationToken) =>
        probe.RunAsync(message, tenantContext.TenantId, cancellationToken);
}

public static class SignalReceivedHandler
{
    public static void Handle(SignalReceived message, MessageProbe probe, ITenantContext tenantContext) =>
        probe.Record(message, tenantContext.TenantId);
}
