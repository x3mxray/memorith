using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Memorith.TestKit;

/// <summary>
/// An <see cref="IEmbeddingGenerator{TInput,TEmbedding}"/> that returns deterministic, unit-length vectors
/// derived from a hash of each text: the same text always gives the same vector. Dimensions come from
/// <see cref="EmbeddingGenerationOptions.Dimensions"/> when set, else from the constructor. Usage is
/// reported as roughly one token per four characters.
/// </summary>
public sealed class FakeEmbeddingGenerator(int dimensions = 512, string modelId = "fake-embedding") : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<Exception> _failures = new();
    private int _callCount;
    private int _valueCount;

    /// <summary>
    /// Makes the next call throw <paramref name="exception"/> (e.g. a <c>BudgetExceededException</c>) instead of
    /// returning vectors. Queued: call it several times to fail several calls in a row. A failed call still counts
    /// in <see cref="CallCount"/> but not in <see cref="ValueCount"/>.
    /// </summary>
    public FakeEmbeddingGenerator Throw(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        _failures.Enqueue(exception);
        return this;
    }

    public int Dimensions { get; } = dimensions > 0 ? dimensions : throw new ArgumentOutOfRangeException(nameof(dimensions));

    public string ModelId { get; } = modelId;

    /// <summary>Number of <see cref="GenerateAsync"/> calls.</summary>
    public int CallCount => Volatile.Read(ref _callCount);

    /// <summary>Total number of texts embedded.</summary>
    public int ValueCount => Volatile.Read(ref _valueCount);

    /// <summary>Options of the most recent call (a copy).</summary>
    public EmbeddingGenerationOptions? LastOptions { get; private set; }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        cancellationToken.ThrowIfCancellationRequested();

        var texts = values.ToList();
        Interlocked.Increment(ref _callCount);
        if (_failures.TryDequeue(out var failure))
        {
            return Task.FromException<GeneratedEmbeddings<Embedding<float>>>(failure);
        }

        Interlocked.Add(ref _valueCount, texts.Count);
        LastOptions = options?.Clone();

        var dims = options?.Dimensions ?? Dimensions;
        var result = new GeneratedEmbeddings<Embedding<float>>(texts.Select(t => new Embedding<float>(Vector(t, dims)) { ModelId = ModelId }))
        {
            Usage = new UsageDetails
            {
                InputTokenCount = texts.Sum(t => (long)(t.Length / 4) + 1),
            },
        };
        result.Usage.TotalTokenCount = result.Usage.InputTokenCount;
        return Task.FromResult(result);
    }

    /// <summary>The vector this generator returns for <paramref name="text"/>.</summary>
    public static float[] Vector(string text, int dimensions)
    {
        ArgumentNullException.ThrowIfNull(text);

        var seed = BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0);
#pragma warning disable CA5394 // Not security-sensitive: a seeded generator gives deterministic test vectors.
        var random = new Random(seed);
        var vector = new float[dimensions];
        for (var i = 0; i < dimensions; i++)
        {
            vector[i] = (float)((random.NextDouble() * 2) - 1);
        }
#pragma warning restore CA5394

        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        for (var i = 0; i < dimensions; i++)
        {
            vector[i] /= norm;
        }

        return vector;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType == typeof(EmbeddingGeneratorMetadata))
        {
            return new EmbeddingGeneratorMetadata("fake", null, ModelId, Dimensions);
        }

        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
    }
}
