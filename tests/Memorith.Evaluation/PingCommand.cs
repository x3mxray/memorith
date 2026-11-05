using System.Diagnostics;
using System.Globalization;
using Memorith.Core.Ai;
using Memorith.Infrastructure.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memorith.Evaluation;

/// <summary><c>ping --role X</c>: one tiny real call through <see cref="IAiRoleResolver"/>.</summary>
internal static class PingCommand
{
    public static async Task<int> RunAsync(IConfiguration configuration, string[] args, CancellationToken cancellationToken)
    {
        var roleName = Option(args, "--role") ?? nameof(AiRole.Extraction);
        var tenant = Option(args, "--tenant") ?? "evaluation";
        var prompt = Option(args, "--prompt") ?? "Reply with the single word: pong";

        if (!Enum.TryParse<AiRole>(roleName, ignoreCase: true, out var role) || !Enum.IsDefined(role))
        {
            Console.Error.WriteLine($"Unknown role '{roleName}'. Known roles: {string.Join(", ", Enum.GetNames<AiRole>())}.");
            return 2;
        }

        var services = new ServiceCollection()
            .AddLogging(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning))
            .AddMemorithAi(configuration);
        await using var provider = services.BuildServiceProvider();

        try
        {
            var resolver = provider.GetRequiredService<IAiRoleResolver>();
            var calculator = provider.GetRequiredService<AiCostCalculator>();
            var info = resolver.Describe(role);
            Console.WriteLine($"Role:     {role}");
            Console.WriteLine($"Provider: {info.Provider}");
            Console.WriteLine($"Model:    {info.Model}");

            using var scope = AiCallContext.Begin(tenant);
            var stopwatch = Stopwatch.StartNew();
            UsageDetails? usage;

            if (role == AiRole.Embedding)
            {
                var result = await resolver.GetEmbeddingGenerator(role).GenerateAsync([prompt], cancellationToken: cancellationToken);
                usage = result.Usage;
                Console.WriteLine($"Vector:   {result[0].Vector.Length} dimensions");
            }
            else
            {
                var response = await resolver.GetChatClient(role).GetResponseAsync(prompt, cancellationToken: cancellationToken);
                usage = response.Usage;
                Console.WriteLine($"Reply:    {response.Text.Trim()}");
                Console.WriteLine($"Served:   {response.ModelId}");
            }

            stopwatch.Stop();
            Console.WriteLine($"Latency:  {stopwatch.ElapsedMilliseconds} ms");
            Console.WriteLine(
                $"Tokens:   input {usage?.InputTokenCount ?? 0} (cached {usage?.CachedInputTokenCount ?? 0}), " +
                $"output {usage?.OutputTokenCount ?? 0} (reasoning {usage?.ReasoningTokenCount ?? 0})");
            var cost = calculator.Estimate(info.Model, usage);
            Console.WriteLine(cost is null
                ? "Cost:     unknown (no Ai:Pricing entry for this model)"
                : string.Create(CultureInfo.InvariantCulture, $"Cost:     ${cost:0.00000000} (estimate from the indicative Ai:Pricing table)"));
            return 0;
        }
        catch (AiConfigurationException ex)
        {
            Console.Error.WriteLine($"Configuration error: {ex.Message}");
            return 1;
        }
        catch (OptionsValidationException ex)
        {
            Console.Error.WriteLine($"Invalid Ai configuration: {string.Join(" ", ex.Failures)}");
            return 1;
        }
        catch (BudgetExceededException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.ClientModel.ClientResultException or Polly.Timeout.TimeoutRejectedException)
        {
            Console.Error.WriteLine($"Model call failed: {ex.Message}");
            return 1;
        }
    }

    private static string? Option(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
