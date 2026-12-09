using Memorith.ServiceDefaults;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Memorith.IntegrationTests.Hosting;

/// <summary>
/// <c>MEMORITH_SETTINGS</c> (T4d.4): a tenant's settings files sit above the service's appsettings and below
/// user-secrets, the environment and the command line. No database needed.
/// </summary>
public sealed class SettingsFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("memorith-settings-").FullName;

    [Fact]
    public void Listed_files_override_appsettings_and_the_command_line_overrides_them()
    {
        File.WriteAllText(Path.Combine(_root, "appsettings.json"), """{ "A": "base", "B": "base", "C": "base", "D": "base" }""");
        File.WriteAllText(Path.Combine(_root, "appsettings.Testing.json"), """{ "D": "environment file" }""");
        var tenant = Path.Combine(_root, "tenant", "appsettings.tenant.json");
        Directory.CreateDirectory(Path.GetDirectoryName(tenant)!);
        File.WriteAllText(tenant, """{ "B": "tenant", "C": "tenant", "D": "tenant" }""");
        File.WriteAllText(Path.Combine(_root, "second.json"), """{ "C": "second" }""");

        // A relative path resolves against the content root; later files win over earlier ones.
        var builder = Create(
            $"--{ServiceDefaultsExtensions.SettingsFilesVariable}={tenant}; second.json",
            "--B=command line");
        builder.AddSettingsFiles();

        builder.Configuration["A"].ShouldBe("base");
        builder.Configuration["B"].ShouldBe("command line");
        builder.Configuration["C"].ShouldBe("second");
        builder.Configuration["D"].ShouldBe("tenant", "the settings files sit above appsettings.{Environment}.json");
    }

    [Fact]
    public void Without_the_variable_nothing_changes()
    {
        File.WriteAllText(Path.Combine(_root, "appsettings.json"), """{ "A": "base" }""");
        var builder = Create();
        var sources = builder.Configuration.Sources.Count;

        builder.AddSettingsFiles();

        builder.Configuration.Sources.Count.ShouldBe(sources);
        builder.Configuration["A"].ShouldBe("base");
    }

    [Fact]
    public void A_missing_file_stops_the_start()
    {
        var builder = Create($"--{ServiceDefaultsExtensions.SettingsFilesVariable}=missing.json");

        Should.Throw<FileNotFoundException>(() => builder.AddSettingsFiles()).Message.ShouldContain("missing.json");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private HostApplicationBuilder Create(params string[] args) => Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = args,
        ContentRootPath = _root,
        EnvironmentName = "Testing",
    });
}
