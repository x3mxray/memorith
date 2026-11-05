using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Memorith.TestKit;

/// <summary>
/// A scripted <see cref="IChatClient"/>: responses (or exceptions) are dequeued in order, every request
/// is recorded, and each response reports the token usage it was scripted with.
/// </summary>
public sealed class FakeChatClient(string modelId = "fake-chat") : IChatClient
{
    private readonly Queue<Func<ChatResponse>> _script = new();
    private readonly List<FakeChatRequest> _requests = [];
    private readonly Lock _lock = new();

    public string ModelId { get; } = modelId;

    /// <summary>Requests received so far, in order.</summary>
    public IReadOnlyList<FakeChatRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    public FakeChatRequest LastRequest => Requests[^1];

    /// <summary>Queues a text response with the given usage.</summary>
    public FakeChatClient Respond(string text, long inputTokens = 100, long outputTokens = 20, long cachedInputTokens = 0)
    {
        var usage = new UsageDetails
        {
            InputTokenCount = inputTokens,
            CachedInputTokenCount = cachedInputTokens,
            OutputTokenCount = outputTokens,
            TotalTokenCount = inputTokens + outputTokens,
        };
        return Respond(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { ModelId = ModelId, Usage = usage });
    }

    /// <summary>Queues a fully built response.</summary>
    public FakeChatClient Respond(ChatResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        lock (_lock)
        {
            _script.Enqueue(() => response);
        }

        return this;
    }

    /// <summary>Queues a failure: the next call throws <paramref name="exception"/>.</summary>
    public FakeChatClient Throw(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_lock)
        {
            _script.Enqueue(() => throw exception);
        }

        return this;
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Next(messages, options));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = Next(messages, options);
        foreach (var update in response.ToChatResponseUpdates())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType == typeof(ChatClientMetadata))
        {
            return new ChatClientMetadata("fake", null, ModelId);
        }

        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
    }

    private ChatResponse Next(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        Func<ChatResponse> step;
        lock (_lock)
        {
            _requests.Add(new FakeChatRequest([.. messages], options?.Clone()));
            if (!_script.TryDequeue(out step!))
            {
                throw new InvalidOperationException($"{nameof(FakeChatClient)}: no scripted response left for request #{_requests.Count}. Call Respond(...) first.");
            }
        }

        return step();
    }
}

/// <summary>A request seen by <see cref="FakeChatClient"/>. <see cref="Options"/> is a copy taken at call time.</summary>
public sealed record FakeChatRequest(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options);
