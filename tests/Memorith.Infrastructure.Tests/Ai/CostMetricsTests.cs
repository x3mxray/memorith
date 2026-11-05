using System.Diagnostics.Metrics;
using Memorith.Core.Ai;
using Memorith.Infrastructure.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Ai;

public class CostMetricsTests
{
    private static AiCostCalculator Calculator(IDictionary<string, string?>? values = null)
    {
        var options = new AiOptions();
        new ConfigurationBuilder()
            .AddInMemoryCollection(values ?? new Dictionary<string, string?>())
            .Build()
            .GetSection(AiOptions.SectionName)
            .Bind(options);
        return new AiCostCalculator(Options.Create(options));
    }

    [Fact]
    public void Extraction_batch_cost_matches_the_cost_analysis()
    {
        // llm-cost-analysis Ã‚Â§3: 3,000 input tokens (1,500 cached), 300 output, gpt-5-nano Ã¢â€°Ë† $0.00020.
        var usage = new UsageDetails { InputTokenCount = 3000, CachedInputTokenCount = 1500, OutputTokenCount = 300 };

        var cost = Calculator().Estimate("gpt-5-nano", usage);

        // 1,500 Ãƒâ€” 0.05 + 1,500 Ãƒâ€” 0.005 + 300 Ãƒâ€” 0.40 = 202.5 per 1M
        cost.ShouldBe(0.0002025m);
    }

    [Fact]
    public void Cached_input_is_billed_at_the_cached_rate()
    {
        var calculator = Calculator();
        var uncached = calculator.Estimate("gpt-5-mini", new UsageDetails { InputTokenCount = 1_000_000 });
        var cached = calculator.Estimate("gpt-5-mini", new UsageDetails { InputTokenCount = 1_000_000, CachedInputTokenCount = 1_000_000 });

        uncached.ShouldBe(0.25m);
        cached.ShouldBe(0.025m);
    }

    [Fact]
    public void Embedding_cost_uses_input_tokens()
    {
        Calculator().Estimate("text-embedding-3-small", new UsageDetails { InputTokenCount = 300 }).ShouldBe(0.000006m);
    }

    [Fact]
    public void Unknown_models_have_no_cost_and_configuration_can_add_prices()
    {
        var calculator = Calculator(new Dictionary<string, string?>
        {
            ["Ai:Pricing:my-model:InputPerMillion"] = "1",
            ["Ai:Pricing:my-model:OutputPerMillion"] = "2",
            ["Ai:Pricing:gpt-5-nano:OutputPerMillion"] = "0.5",
        });

        calculator.Estimate("unknown", new UsageDetails { InputTokenCount = 10 }).ShouldBeNull();
        calculator.Estimate("my-model", new UsageDetails { InputTokenCount = 1_000_000, OutputTokenCount = 1_000_000 }).ShouldBe(3m);

        // Overriding one field keeps the other defaults.
        calculator.Estimate("gpt-5-nano", new UsageDetails { InputTokenCount = 1_000_000, OutputTokenCount = 1_000_000 }).ShouldBe(0.55m);
    }

    [Fact]
    public async Task Tokens_and_cost_metrics_are_tagged_with_role_model_and_tenant()
    {
        using var host = new AiTestHost(new Dictionary<string, string?> { ["Ai:Budget:DailyTokenLimitPerTenant"] = "0" });
        host.Factory.Chat("gpt-5-nano").Respond("ok", inputTokens: 3000, outputTokens: 300, cachedInputTokens: 1500).Respond("ok", inputTokens: 10, outputTokens: 0);
        using var recorder = new MetricRecorder(host.Services.GetRequiredService<IMeterFactory>());

        using (AiCallContext.Begin("tenant-a"))
        {
            await host.Resolver.GetChatClient(AiRole.Extraction).GetResponseAsync("hi", cancellationToken: TestContext.Current.CancellationToken);
        }

        using (AiCallContext.Begin("tenant-a", roleTag: AiRole.Playground))
        {
            await host.Resolver.GetChatClient(AiRole.Extraction).GetResponseAsync("hi", cancellationToken: TestContext.Current.CancellationToken);
        }

        var tokens = recorder.Measurements.Where(m => m.Instrument == AiTelemetry.TokensInstrument).ToList();
        tokens.ShouldContain(m => m.Value == 1500 && m.Tags["token_type"] == "input" && m.Tags["role"] == "Extraction");
        tokens.ShouldContain(m => m.Value == 1500 && m.Tags["token_type"] == "cached_input");
        tokens.ShouldContain(m => m.Value == 300 && m.Tags["token_type"] == "output");
        tokens.ShouldAllBe(m => m.Tags["model"] == "gpt-5-nano" && m.Tags["tenant"] == "tenant-a");
        tokens.ShouldContain(m => m.Value == 10 && m.Tags["role"] == "Playground");

        var cost = recorder.Measurements.Where(m => m.Instrument == AiTelemetry.CostInstrument).ToList();
        cost.Count.ShouldBe(2);
        cost[0].Value.ShouldBe(0.0002025, tolerance: 1e-12);
        cost[0].Tags["role"].ShouldBe("Extraction");
        cost[1].Tags["role"].ShouldBe("Playground");
    }

    [Fact]
    public void Default_prices_are_the_indicative_ones_from_the_cost_analysis()
    {
        using var host = new AiTestHost();
        var pricing = host.Services.GetRequiredService<IOptions<AiOptions>>().Value.Pricing;

        pricing["gpt-5-nano"].OutputPerMillion.ShouldBe(0.40m);
        pricing["gpt-5-mini"].CachedInputPerMillion.ShouldBe(0.025m);
        pricing["text-embedding-3-small"].InputPerMillion.ShouldBe(0.02m);
    }

    private sealed record Measurement(string Instrument, double Value, Dictionary<string, string?> Tags);

    /// <summary>Captures measurements from meters created by one service provider's <see cref="IMeterFactory"/>.</summary>
    private sealed class MetricRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<Measurement> _measurements = [];

        public MetricRecorder(IMeterFactory factory)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Meter.Name == AiTelemetry.SourceName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
            _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
            _listener.SetMeasurementEventCallback<int>((i, v, tags, _) => Add(i, v, tags));
            _listener.Start();
        }

        public IReadOnlyList<Measurement> Measurements
        {
            get
            {
                lock (_measurements)
                {
                    return [.. _measurements];
                }
            }
        }

        public void Dispose() => _listener.Dispose();

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = new Dictionary<string, string?>();
            foreach (var tag in tags)
            {
                map[tag.Key] = tag.Value?.ToString();
            }

            lock (_measurements)
            {
                _measurements.Add(new Measurement(instrument.Name, value, map));
            }
        }
    }
}
