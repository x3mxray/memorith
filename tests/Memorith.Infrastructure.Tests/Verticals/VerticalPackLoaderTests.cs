using Memorith.Core.Catalog;
using Memorith.Core.Recommendations;
using Memorith.Core.Verticals;
using Memorith.Infrastructure.Verticals;
using Memorith.TestKit.Verticals;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Verticals;

/// <summary>Loading, selecting and overriding vertical packs through configuration (T3c.1).</summary>
public sealed class VerticalPackLoaderTests : IDisposable
{
    private static readonly Guid TravelTenant = Guid.Parse("7ae1a000-0000-4000-8000-000000000001");
    private static readonly Guid RetailTenant = Guid.Parse("7ae1a000-0000-4000-8000-000000000002");

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "memorith-packs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void The_built_in_packs_are_embedded_and_load()
    {
        VerticalPackLoader.BuiltInPacks.ShouldBe(["retail", "travel"]);
        var loader = new VerticalPackLoader(Config());

        loader.Load("retail").ToString().ShouldBe("retail.v1");
        loader.Load("travel").ToString().ShouldBe("travel.v1");
    }

    [Theory]
    [InlineData("retail")]
    [InlineData("travel")]
    public void Configuration_and_json_readings_give_the_same_pack(string name)
    {
        var loaded = new VerticalPackLoader(Config()).Load(name);
        var tested = name == "retail" ? TestVerticals.Retail : TestVerticals.Travel;

        loaded.Predicates.All.ShouldBe(tested.Predicates.All);
        loaded.AboutOthers.ShouldBe(tested.AboutOthers);
        loaded.Features.ShouldBe(tested.Features);
        loaded.PreFilterPhrases.ShouldBe(tested.PreFilterPhrases);
        loaded.ItemKinds.Select(k => (k.Name, string.Join(",", k.Attributes))).ShouldBe(tested.ItemKinds.Select(k => (k.Name, string.Join(",", k.Attributes))));
        loaded.Explanations.OrderBy(e => e.Key, StringComparer.Ordinal).ShouldBe(tested.Explanations.OrderBy(e => e.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void A_tenant_switches_to_travel_with_configuration_only()
    {
        using var services = Services(new()
        {
            [$"Vertical:Tenants:{TravelTenant}:Pack"] = "travel",
        });
        var packs = services.GetRequiredService<IVerticalPackProvider>();

        packs.Get(TravelTenant).Name.ShouldBe("travel");
        packs.Get(RetailTenant).Name.ShouldBe("retail");
        packs.Get(Guid.NewGuid()).ShouldBeSameAs(packs.Get(RetailTenant));

        // The recommendation explanations follow the tenant's pack.
        var settings = new OptionsRecommendationSettingsProvider(() => new RecommendationOptions(), () => new CatalogOptions(), packs);
        settings.Get(TravelTenant, "home").ExplanationTemplates[ExplanationTemplates.Popular].ShouldBe("Popular with travellers right now");
        settings.Get(RetailTenant, "home").ExplanationTemplates[ExplanationTemplates.Popular].ShouldBe("Popular right now");
    }

    [Fact]
    public void The_default_pack_is_configurable()
    {
        using var services = Services(new() { ["Vertical:Pack"] = "travel" });

        services.GetRequiredService<IVerticalPackProvider>().Get(RetailTenant).Name.ShouldBe("travel");
    }

    [Fact]
    public void Configuration_overrides_pack_values_per_pack_and_per_tenant()
    {
        using var services = Services(new()
        {
            ["Vertical:Packs:retail:Explanations:reason.popular"] = "Trending",
            ["Vertical:Packs:retail:Features:Sizes"] = "false",
            [$"Vertical:Tenants:{TravelTenant}:Overrides:Predicates:shops_for:Semantics"] = "positive",
            [$"Vertical:Tenants:{TravelTenant}:Overrides:PreFilterPhrases:46"] = "booking status",
        });
        var packs = services.GetRequiredService<IVerticalPackProvider>();

        var retail = packs.Get(RetailTenant);
        retail.Explanations[ExplanationTemplates.Popular].ShouldBe("Trending");
        retail.Features.Sizes.ShouldBeFalse();
        retail.Predicates.SemanticsOf("shops_for").ShouldBe(PredicateSemantics.Neutral);

        var overridden = packs.Get(TravelTenant);
        overridden.Name.ShouldBe("retail");
        overridden.Explanations[ExplanationTemplates.Popular].ShouldBe("Trending");
        overridden.Predicates.IsPositive("shops_for").ShouldBeTrue();
        overridden.PreFilterPhrases.Count.ShouldBe(retail.PreFilterPhrases.Count + 1);
        overridden.PreFilterPhrases[^1].ShouldBe("booking status");

        // Recommendation configuration still wins over the pack.
        var options = new RecommendationOptions();
        options.Defaults.Explanations[ExplanationTemplates.Popular] = "Hot";
        new OptionsRecommendationSettingsProvider(() => options, null, packs).Get(RetailTenant, "home")
            .ExplanationTemplates[ExplanationTemplates.Popular].ShouldBe("Hot");
    }

    [Fact]
    public void A_custom_pack_loads_from_the_packs_folder()
    {
        WritePack("events", """
            {
              "name": "events", "version": 2, "aboutOthers": "drop", "promptFragment": "retail.v1",
              "predicates": { "is": { "semantics": "state" }, "attended": { "semantics": "experienced" } },
              "itemKinds": [ { "name": "concert", "attributes": [ "genre" ] } ]
            }
            """);
        using var services = Services(new()
        {
            ["Vertical:PacksPath"] = _folder,
            [$"Vertical:Tenants:{TravelTenant}:Pack"] = "events",
        });

        var pack = services.GetRequiredService<IVerticalPackProvider>().Get(TravelTenant);

        pack.ToString().ShouldBe("events.v2");
        pack.Predicates.IsExperienced("attended").ShouldBeTrue();
        pack.Explanations.ShouldBeEmpty();
    }

    [Fact]
    public void A_pack_on_a_template_with_a_fragment_slot_needs_a_fragment()
    {
        WritePack("bare", """
            {
              "name": "bare", "version": 1, "aboutOthers": "drop",
              "predicates": { "is": { "semantics": "state" } },
              "itemKinds": [ { "name": "item", "attributes": [] } ]
            }
            """);
        var loader = new VerticalPackLoader(Config(new() { ["Vertical:PacksPath"] = _folder }));

        Should.Throw<VerticalPackException>(() => loader.Load("bare"))
            .Errors.ShouldBe(["extractionPrompt 'extraction.v3' needs a promptFragment."]);

        // A pack may stay on a template without a fragment slot, by configuration too.
        var v2 = new VerticalPackLoader(Config(new() { ["Vertical:PacksPath"] = _folder, ["Vertical:Packs:bare:ExtractionPrompt"] = "extraction.v2" }));
        v2.Load("bare").ExtractionPrompt.ShouldBe("extraction.v2");
    }

    [Fact]
    public void The_built_in_packs_use_extraction_v3_with_their_own_fragment()
    {
        var loader = new VerticalPackLoader(Config());

        foreach (var name in VerticalPackLoader.BuiltInPacks)
        {
            var pack = loader.Load(name);
            pack.ExtractionPrompt.ShouldBe("extraction.v3");
            pack.PromptFragment.ShouldBe($"{name}.v1");
            pack.AssistantPrompt.ShouldBe("assistant.v1");
            pack.AssistantFragment.ShouldBe($"assistant.{name}.v1");
            pack.AskPrompt.ShouldBe("ask.v1");
            pack.AskFragment.ShouldBe($"ask.{name}.v1");
        }
    }

    [Fact]
    public void An_unknown_pack_fails_with_the_built_in_names() =>
        Should.Throw<VerticalPackException>(() => new VerticalPackLoader(Config()).Load("cruise"))
            .Message.ShouldBe("Vertical pack 'cruise' does not exist. Built-in packs: retail, travel.");

    [Fact]
    public void A_pack_name_cannot_leave_the_packs_folder() =>
        Should.Throw<VerticalPackException>(() => new VerticalPackLoader(Config(new() { ["Vertical:PacksPath"] = _folder })).Load("../retail"))
            .Message.ShouldContain("must be lower case letters");

    [Fact]
    public void An_unknown_key_in_a_pack_fails()
    {
        WritePack("typo", """{ "name": "typo", "version": 1, "aboutOthers": "drop", "predicate": { "is": { "semantics": "state" } } }""");

        Should.Throw<VerticalPackException>(() => new VerticalPackLoader(Config(new() { ["Vertical:PacksPath"] = _folder })).Load("typo"))
            .Message.ShouldContain("'predicate'");
    }

    [Fact]
    public void Duplicate_keys_in_a_pack_fail()
    {
        WritePack("dupe", """
            { "name": "dupe", "version": 1, "aboutOthers": "drop",
              "predicates": { "is": { "semantics": "state" }, "IS": { "semantics": "positive" } },
              "itemKinds": [ { "name": "product" } ] }
            """);

        Should.Throw<VerticalPackException>(() => new VerticalPackLoader(Config(new() { ["Vertical:PacksPath"] = _folder })).Load("dupe"))
            .Message.ShouldContain("pack.json is not valid");
    }

    [Fact]
    public void Startup_fails_with_every_problem_of_every_configured_pack()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vertical:Packs:retail:Predicates:owns:Semantics"] = "had",
            [$"Vertical:Tenants:{TravelTenant}:Pack"] = "travel",
            [$"Vertical:Tenants:{TravelTenant}:Overrides:ItemKinds:2:Name"] = "hotel",
            ["Vertical:Tenants:shop:Pack"] = "travel",
        });
        builder.Services.AddMemorithVerticals();
        using var host = builder.Build();

        var ex = Should.Throw<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult());

        ex.Failures.Count().ShouldBe(3);
        ex.Message.ShouldContain("predicate 'owns': unknown semantics 'had'");
        ex.Message.ShouldContain("itemKinds: kind 'hotel' is listed twice.");
        ex.Message.ShouldContain("Vertical:Tenants:shop: the key must be a tenant id (GUID).");
    }

    [Fact]
    public void Registering_twice_is_harmless()
    {
        var services = new ServiceCollection().AddSingleton<IConfiguration>(Config());
        services.AddMemorithVerticals().AddMemorithVerticals();
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IValidateOptions<VerticalOptions>>().Count().ShouldBe(1);
        provider.GetRequiredService<IOptions<VerticalOptions>>().Value.Pack.ShouldBe("retail");
    }

    private void WritePack(string name, string json)
    {
        Directory.CreateDirectory(Path.Combine(_folder, name));
        File.WriteAllText(Path.Combine(_folder, name, "pack.json"), json);
    }

    private static IConfigurationRoot Config(Dictionary<string, string?>? values = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(values ?? []).Build();

    private static ServiceProvider Services(Dictionary<string, string?> values)
    {
        var services = new ServiceCollection().AddSingleton<IConfiguration>(Config(values));
        services.AddMemorithVerticals();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }
}
