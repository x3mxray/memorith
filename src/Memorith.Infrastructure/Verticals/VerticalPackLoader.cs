using System.Collections.Frozen;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Ai;
using Microsoft.Extensions.Configuration;

namespace Memorith.Infrastructure.Verticals;

/// <summary>
/// The <c>Vertical</c> configuration section (ADR-0015): which pack each tenant uses. Pack values are overridden
/// through <c>Vertical:Packs:{pack}:...</c> (every tenant on that pack) and
/// <c>Vertical:Tenants:{tenantId}:Overrides:...</c> (one tenant); those are read as raw configuration by
/// <see cref="VerticalPackLoader"/>, not bound here.
/// </summary>
public sealed class VerticalOptions
{
    public const string SectionName = "Vertical";

    public const string DefaultPack = "retail";

    /// <summary>The pack of every tenant without its own <c>Tenants:{tenantId}:Pack</c>.</summary>
    public string Pack { get; set; } = DefaultPack;

    /// <summary>
    /// A folder of custom packs, one sub-folder per pack (<c>{PacksPath}/{name}/pack.json</c>). Relative to the
    /// content root. A custom pack with a built-in pack's name replaces the built-in pack.
    /// </summary>
    public string? PacksPath { get; set; }

    /// <summary>Per tenant, keyed by tenant id (GUID, <c>D</c> format).</summary>
    public Dictionary<string, TenantVerticalOptions> Tenants { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>One tenant's pack choice. Its pack-value overrides live under <c>Vertical:Tenants:{tenantId}:Overrides</c>.</summary>
public sealed class TenantVerticalOptions
{
    /// <summary>The tenant's pack; empty for <see cref="VerticalOptions.Pack"/>.</summary>
    public string? Pack { get; set; }
}

/// <summary>
/// Loads a vertical pack: its <c>pack.json</c> (from <see cref="VerticalOptions.PacksPath"/>, else the built-in packs
/// embedded in this assembly from <c>Verticals/{name}/pack.json</c>), then the configuration overrides for the pack,
/// then the tenant's, layered like any other configuration (a later source wins per key; lists merge by index). The
/// result is validated by <see cref="VerticalPackCompiler"/>.
/// </summary>
public sealed class VerticalPackLoader
{
    private const string ResourcePrefix = "Memorith.Verticals.";
    private const string ResourceSuffix = ".pack.json";

    private static readonly FrozenDictionary<string, string> BuiltInResources = typeof(VerticalPackLoader).Assembly
        .GetManifestResourceNames()
        .Select(n => (Resource: n, Normalized: n.Replace('\\', '.').Replace('/', '.')))
        .Where(n => n.Normalized.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.Normalized.EndsWith(ResourceSuffix, StringComparison.Ordinal))
        .ToFrozenDictionary(
            n => n.Normalized[ResourcePrefix.Length..^ResourceSuffix.Length],
            n => n.Resource,
            StringComparer.Ordinal);

    private readonly IConfiguration _configuration;
    private readonly string _contentRoot;

    public VerticalPackLoader(IConfiguration configuration, string? contentRoot = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _configuration = configuration;
        _contentRoot = string.IsNullOrWhiteSpace(contentRoot) ? Directory.GetCurrentDirectory() : contentRoot;
    }

    /// <summary>The names of the packs embedded in Memorith (<c>retail</c>, <c>travel</c>).</summary>
    public static IReadOnlyList<string> BuiltInPacks { get; } = [.. BuiltInResources.Keys.Order(StringComparer.Ordinal)];

    /// <summary>
    /// Loads pack <paramref name="name"/> with the configuration overrides for it and, when
    /// <paramref name="tenantKey"/> is set, the tenant's overrides.
    /// </summary>
    /// <exception cref="VerticalPackException">The pack is missing, is not valid JSON, has unknown keys or fails validation.</exception>
    public VerticalPack Load(string name, string? tenantKey = null)
    {
        name = name?.Trim() ?? string.Empty;
        if (name.Length == 0 || !name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-'))
        {
            throw new VerticalPackException($"Vertical pack name '{name}' must be lower case letters, digits, '_' or '-'.");
        }

        IConfigurationRoot root;
        using (var json = Open(name))
        {
            var builder = new ConfigurationBuilder().AddJsonStream(json);
            builder.AddInMemoryCollection(Overrides($"{VerticalOptions.SectionName}:Packs:{name}"));
            if (!string.IsNullOrWhiteSpace(tenantKey))
            {
                builder.AddInMemoryCollection(Overrides($"{VerticalOptions.SectionName}:Tenants:{tenantKey}:Overrides"));
            }

            try
            {
                root = builder.Build();
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or System.Text.Json.JsonException)
            {
                throw new VerticalPackException($"Vertical pack '{name}': pack.json is not valid: {ex.Message}", ex);
            }
        }

        var definition = new VerticalPackDefinition();
        try
        {
            root.Bind(definition, o => o.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException ex)
        {
            throw new VerticalPackException($"Vertical pack '{name}': {ex.Message}", ex);
        }

        var pack = VerticalPackCompiler.Compile(definition, name, PromptLibrary.FragmentExists, PromptLibrary.Exists);
        if (pack.PromptFragment is null && PromptLibrary.TakesFragment(pack.ExtractionPrompt))
        {
            throw new VerticalPackException(
                $"Vertical pack '{name}' is invalid:", [$"extractionPrompt '{pack.ExtractionPrompt}' needs a promptFragment."]);
        }

        return pack;
    }

    private Stream Open(string name)
    {
        var path = CustomPath(name);
        if (path is not null && File.Exists(path))
        {
            return File.OpenRead(path);
        }

        if (BuiltInResources.TryGetValue(name, out var resource)
            && typeof(VerticalPackLoader).Assembly.GetManifestResourceStream(resource) is { } stream)
        {
            return stream;
        }

        var where = path is null ? string.Empty : $" No {path} either.";
        throw new VerticalPackException(
            $"Vertical pack '{name}' does not exist. Built-in packs: {string.Join(", ", BuiltInPacks)}.{where}");
    }

    private string? CustomPath(string name)
    {
        var folder = _configuration[$"{VerticalOptions.SectionName}:{nameof(VerticalOptions.PacksPath)}"];
        return string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(Path.GetFullPath(folder, _contentRoot), name, "pack.json");
    }

    private IEnumerable<KeyValuePair<string, string?>> Overrides(string section) =>
        _configuration.GetSection(section).AsEnumerable(makePathsRelative: true).Where(kv => kv.Value is not null).ToList();
}
