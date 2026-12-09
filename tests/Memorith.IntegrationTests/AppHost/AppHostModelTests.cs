using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Shouldly;

namespace Memorith.IntegrationTests.AppHost;

/// <summary>
/// Checks the shape of the Aspire application model without starting any resource (no Docker needed).
/// </summary>
public class AppHostModelTests
{
    private static readonly string[] Services = ["api", "workers", "admin"];

    [Fact]
    public async Task Default_model_has_pgvector_postgres_and_no_valkey()
    {
        var builder = await CreateBuilderAsync();

        var postgres = builder.Resources.OfType<PostgresServerResource>().Single();
        postgres.TryGetContainerImageName(out var image).ShouldBeTrue();
        image.ShouldBe("docker.io/pgvector/pgvector:pg17");
        postgres.Annotations.OfType<ContainerMountAnnotation>().ShouldContain(m => m.Type == ContainerMountType.Volume);

        builder.Resources.OfType<PostgresDatabaseResource>().Single().DatabaseName.ShouldBe("memorith");
        builder.Resources.OfType<ValkeyResource>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Services_get_the_database_the_broker_and_wait_for_the_migrator()
    {
        var builder = await CreateBuilderAsync();
        var migrator = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == "migrator");

        migrator.Annotations.OfType<CommandLineArgsCallbackAnnotation>().ShouldNotBeEmpty();
        var migratorArgs = await ArgumentsOf(migrator);
        migratorArgs.ShouldContain("migrate");

        foreach (var name in Services)
        {
            var service = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == name);

            service.Annotations.OfType<WaitAnnotation>()
                .ShouldContain(w => w.Resource == migrator && w.WaitType == WaitType.WaitForCompletion);

            var env = await EnvironmentOf(service);
            env.ShouldContainKey("ConnectionStrings__memorith");
            env["Messaging__Transport"].ShouldBe("postgres");
            env.ShouldNotContainKey("ConnectionStrings__valkey");
        }
    }

    [Fact]
    public async Task Admin_waits_for_its_own_migrator_which_runs_after_the_main_migrator()
    {
        var builder = await CreateBuilderAsync();
        var migrator = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == "migrator");
        var adminMigrator = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == "admin-migrator");
        var admin = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == "admin");

        (await ArgumentsOf(adminMigrator)).ShouldContain("migrate");
        adminMigrator.Annotations.OfType<WaitAnnotation>()
            .ShouldContain(w => w.Resource == migrator && w.WaitType == WaitType.WaitForCompletion);
        admin.Annotations.OfType<WaitAnnotation>()
            .ShouldContain(w => w.Resource == adminMigrator && w.WaitType == WaitType.WaitForCompletion);

        var env = await EnvironmentOf(adminMigrator);
        env.ShouldContainKey("ConnectionStrings__memorith");
        env.ShouldNotContainKey("MEMORITH_ADMIN_PASSWORD");
    }

    [Fact]
    public async Task Admin_password_parameter_seeds_the_first_admin_through_the_admin_migrator()
    {
        var builder = await CreateBuilderAsync("--Parameters:admin-password=Local-Admin-Pass-1", "--Parameters:admin-user=root");
        var adminMigrator = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == "admin-migrator");

        var env = await EnvironmentOf(adminMigrator);

        env["Admin__Seed__User"].ShouldBe("root");
        env["MEMORITH_ADMIN_PASSWORD"].ShouldBe("Local-Admin-Pass-1");
    }

    [Fact]
    public async Task UseValkey_adds_valkey_and_references_it_from_every_service()
    {
        var builder = await CreateBuilderAsync("--Parameters:UseValkey=true", "--Parameters:Broker=rabbitmq");

        builder.Resources.OfType<ValkeyResource>().ShouldHaveSingleItem();

        foreach (var name in Services)
        {
            var service = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == name);
            var env = await EnvironmentOf(service);
            env.ShouldContainKey("ConnectionStrings__valkey");
            env["Cache__L2"].ShouldBe("valkey");
            env["Messaging__Transport"].ShouldBe("rabbitmq");
        }
    }

    [Fact]
    public async Task Settings_files_reach_every_service_as_absolute_paths_from_the_repository_root()
    {
        var builder = await CreateBuilderAsync("--Settings=samples/verticals/travel/appsettings.travel.json");

        foreach (var name in Services)
        {
            var service = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == name);
            var file = (await EnvironmentOf(service))["MEMORITH_SETTINGS"];
            Path.IsPathFullyQualified(file).ShouldBeTrue(file);
            file.Replace('\\', '/').ShouldEndWith("/samples/verticals/travel/appsettings.travel.json");
            File.Exists(file).ShouldBeTrue(file);
        }

        var migrator = builder.Resources.OfType<ProjectResource>().Single(r => r.Name == "migrator");
        (await EnvironmentOf(migrator)).ShouldNotContainKey("MEMORITH_SETTINGS");

        var plain = await CreateBuilderAsync();
        (await EnvironmentOf(plain.Resources.OfType<ProjectResource>().Single(r => r.Name == "api"))).ShouldNotContainKey("MEMORITH_SETTINGS");
    }

    [Fact]
    public async Task A_settings_file_that_does_not_exist_stops_the_AppHost()
    {
        var error = await Should.ThrowAsync<FileNotFoundException>(() => CreateBuilderAsync("--Settings=samples/verticals/nowhere.json"));
        error.Message.ShouldContain("nowhere.json");
    }

    private static Task<IDistributedApplicationTestingBuilder> CreateBuilderAsync(params string[] args) =>
        DistributedApplicationTestingBuilder.CreateAsync<Projects.Memorith_AppHost>(
            args, TestContext.Current.CancellationToken);

    private static async Task<Dictionary<string, string>> EnvironmentOf(IResourceWithEnvironment resource)
    {
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));

        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            await callback.Callback(context);
        }

        // Only plain strings and parameters are resolved: connection strings need allocated endpoints,
        // which exist only once the app runs, so they are reported by name with an empty value.
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in context.EnvironmentVariables)
        {
            values[key] = value switch
            {
                string text => text,
                ParameterResource parameter => await parameter.GetValueAsync(TestContext.Current.CancellationToken) ?? string.Empty,
                _ => string.Empty,
            };
        }

        return values;
    }

    private static async Task<List<string>> ArgumentsOf(IResourceWithArgs resource)
    {
        var args = new List<object>();
        var context = new CommandLineArgsCallbackContext(args, resource, TestContext.Current.CancellationToken);
        foreach (var callback in resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>())
        {
            await callback.Callback(context);
        }

        return args.Select(a => a.ToString() ?? string.Empty).ToList();
    }
}
