using System.Net;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Shouldly;

namespace Memorith.IntegrationTests.AppHost;

/// <summary>
/// Starts the whole AppHost (needs Docker) and checks that the services come up healthy.
/// </summary>
[Collection(SerialCollection.Name)]
public class AppHostStartupTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(5);

    // Hard stop for the whole test, including shutdown: some Aspire/DCP waits (and disposal) do not observe the
    // token, so under Docker load the test could otherwise hang for an hour. Startup timeout + 2 minutes to stop.
    private const int HardTimeoutMilliseconds = 7 * 60 * 1000;

    [Fact(Timeout = HardTimeoutMilliseconds)]
    public async Task Api_reports_ready_once_the_stack_is_up()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(StartupTimeout);
        try
        {
            await RunAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The AppHost stack did not become ready within {StartupTimeout.TotalMinutes:0} minutes (is Docker overloaded?).");
        }
    }

    private static async Task RunAsync(CancellationToken cancellationToken)
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Memorith_AppHost>(cancellationToken);

        // Tests get a throw-away database (and cache): the named data volumes belong to the developer's local stack.
        RemoveVolumes(builder);

        await using var app = await builder.BuildAsync(cancellationToken);
        await app.StartAsync(cancellationToken);

        // The migrator (`Memorith.Workers migrate`) must apply the migrations and exit 0 before the services start.
        // "Finished" can be published before its exit code, so wait for the code; other terminal states
        // (FailedToStart, e.g. when Docker reports the Postgres container unhealthy) have none and end the wait.
        var migrator = await app.ResourceNotifications.WaitForResourceAsync(
            "migrator",
            e => KnownResourceStates.TerminalStates.Contains(e.Snapshot.State?.Text)
                 && (e.Snapshot.ExitCode is not null || e.Snapshot.State?.Text != KnownResourceStates.Finished),
            cancellationToken);
        migrator.Snapshot.State?.Text.ShouldBe(KnownResourceStates.Finished, "the migrator did not run to completion");
        migrator.Snapshot.ExitCode.ShouldBe(0, "the migrator failed");

        await app.ResourceNotifications.WaitForResourceHealthyAsync("api", cancellationToken);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("admin", cancellationToken);

        // The http endpoint, so the test does not depend on a trusted development certificate.
        using var client = app.CreateHttpClient("api", "http");
        using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), cancellationToken);
        live.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static void RemoveVolumes(IDistributedApplicationTestingBuilder builder)
    {
        foreach (var resource in builder.Resources.OfType<ContainerResource>())
        {
            foreach (var mount in resource.Annotations.OfType<ContainerMountAnnotation>()
                         .Where(m => m.Type == ContainerMountType.Volume).ToList())
            {
                resource.Annotations.Remove(mount);
            }
        }
    }
}
