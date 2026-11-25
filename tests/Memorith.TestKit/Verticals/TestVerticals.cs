using System.Text.Json;
using Memorith.Core.Verticals;

namespace Memorith.TestKit.Verticals;

/// <summary>
/// The built-in vertical packs for tests that have no Infrastructure (Core unit tests): the real
/// <c>src/Memorith.Infrastructure/Verticals/{name}/pack.json</c> files, linked into this assembly and compiled with
/// <see cref="VerticalPackCompiler"/>. Read with System.Text.Json, not configuration, so
/// <c>VerticalPackTests</c> checks that both readings give the same pack.
/// </summary>
public static class TestVerticals
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Lazy<VerticalPack> RetailPack = new(() => Load("retail"));
    private static readonly Lazy<VerticalPack> TravelPack = new(() => Load("travel"));

    /// <summary>The built-in <c>retail</c> pack (today's behaviour).</summary>
    public static VerticalPack Retail => RetailPack.Value;

    /// <summary>The built-in <c>travel</c> pack.</summary>
    public static VerticalPack Travel => TravelPack.Value;

    /// <summary>Compiles a pack from JSON text, the way a <c>pack.json</c> is written.</summary>
    public static VerticalPack FromJson(string json, string? expectedName = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        var definition = JsonSerializer.Deserialize<VerticalPackDefinition>(json, Json)
            ?? throw new InvalidOperationException("The pack JSON is null.");
        return VerticalPackCompiler.Compile(definition, expectedName);
    }

    private static VerticalPack Load(string name)
    {
        var wanted = $"Memorith.TestKit.Verticals.{name}.pack.json";
        var assembly = typeof(TestVerticals).Assembly;
        var resource = assembly.GetManifestResourceNames().FirstOrDefault(n => n.Replace('\\', '.').Replace('/', '.') == wanted)
            ?? throw new InvalidOperationException($"{wanted} is not embedded in Memorith.TestKit.");
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return FromJson(reader.ReadToEnd(), name);
    }
}

/// <summary>An <see cref="IVerticalPackProvider"/> that gives every tenant the same pack.</summary>
public sealed class FixedVerticalPackProvider(VerticalPack pack) : IVerticalPackProvider
{
    public VerticalPack Get(Guid tenantId) => pack;
}
