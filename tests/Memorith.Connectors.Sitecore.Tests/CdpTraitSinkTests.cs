using System.Text.Json;
using Memorith.Core.Cdp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Memorith.Connectors.Sitecore.Tests;

/// <summary>The trait sinks (T4.2, ADR-0018) against <see cref="CdpStub"/>: what each sends for a snapshot with removed keys.</summary>
public sealed class CdpTraitSinkTests : IAsyncLifetime
{
    private const string EventsPath = "/v1/events/v1.2/events?sitecoreContextId=ctx-123&siteId=skywings";
    private const string ExtensionPath = $"/v2.1/guests/{CdpStub.GuestRef}/extensions/ext";

    private readonly CdpStub _stub = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _stub.StartAsync();

    public async ValueTask DisposeAsync() => await _stub.DisposeAsync();

    [Fact]
    public async Task Both_sinks_are_registered_by_name()
    {
        var (_, services) = _stub.Build();
        await using var owned = services;

        services.GetServices<ICdpTraitSink>().Select(s => s.Name).Order().ShouldBe([CdpTraitSinks.DataExtension, CdpTraitSinks.Event]);
    }

    [Fact]
    public async Task The_event_sink_sends_the_snapshot_with_removed_keys_empty()
    {
        _stub.On("POST", EventsPath, new Reply(201, """{"status":"OK","ref":"r-1"}"""));
        var (sink, services) = Sink(CdpTraitSinks.Event);
        await using var owned = services;

        var outcome = await sink.WriteAsync(Write(new() { ["memoryTravelParty"] = "couple" }, ["memoryDiet"], browserId: "b-1"), Ct);

        outcome.ShouldBe(CdpSinkOutcome.Written);
        var body = JsonDocument.Parse(_stub.Requests.ShouldHaveSingleItem().Body).RootElement;
        body.GetProperty("type").GetString().ShouldBe(CdpTraitEvents.EventType);
        body.GetProperty("browser_id").GetString().ShouldBe("b-1");
        var ext = body.GetProperty("ext");
        ext.GetProperty("memoryTravelParty").GetString().ShouldBe("couple");
        ext.GetProperty("memoryDiet").GetString().ShouldBe(string.Empty, "a forgotten fact clears its key");
    }

    [Fact]
    public async Task The_event_sink_needs_a_browser_id_and_at_most_50_attributes()
    {
        var (sink, services) = Sink(CdpTraitSinks.Event);
        await using var owned = services;

        (await sink.WriteAsync(Write(new() { ["memoryA"] = "x" }, [], browserId: null), Ct)).ShouldBe(CdpSinkOutcome.NoTarget);
        var many = Enumerable.Range(1, 51).ToDictionary(i => $"memoryK{i}", i => (object)"v");
        await Should.ThrowAsync<InvalidOperationException>(() => sink.WriteAsync(Write(many, [], browserId: "b-1"), Ct));
        _stub.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_data_extension_sink_upserts_then_deletes_removed_keys()
    {
        _stub.On("PATCH", ExtensionPath, new Reply(200));
        _stub.On("DELETE", ExtensionPath + "/fields?name=memoryDiet", new Reply(204));
        var (sink, services) = Sink(CdpTraitSinks.DataExtension);
        await using var owned = services;

        var outcome = await sink.WriteAsync(Write(new() { ["memoryTravelParty"] = "couple" }, ["memoryDiet"], guestRef: CdpStub.GuestRef), Ct);

        outcome.ShouldBe(CdpSinkOutcome.Written);
        _stub.Requests.Select(r => r.Method).ShouldBe(["PATCH", "DELETE"]);
        JsonDocument.Parse(_stub.Requests[0].Body).RootElement.GetProperty("memoryTravelParty").GetString().ShouldBe("couple");
    }

    [Fact]
    public async Task The_data_extension_sink_needs_a_guest_ref_and_retries_a_guest_cdp_does_not_know()
    {
        _stub.On("PATCH", ExtensionPath, new Reply(404, CdpStub.GuestNotFound));
        _stub.On("POST", $"/v2.1/guests/{CdpStub.GuestRef}/extensions", new Reply(404, CdpStub.GuestNotFound));
        var (sink, services) = Sink(CdpTraitSinks.DataExtension);
        await using var owned = services;

        (await sink.WriteAsync(Write(new() { ["memoryA"] = "x" }, [], guestRef: null), Ct)).ShouldBe(CdpSinkOutcome.NoTarget);
        (await sink.WriteAsync(Write(new() { ["memoryA"] = "x" }, [], guestRef: CdpStub.GuestRef), Ct)).ShouldBe(CdpSinkOutcome.RetryLater);
    }

    private (ICdpTraitSink Sink, ServiceProvider Services) Sink(string name)
    {
        var (_, services) = _stub.Build();
        return (services.GetServices<ICdpTraitSink>().Single(s => s.Name == name), services);
    }

    private static CdpTraitWrite Write(Dictionary<string, object> traits, string[] removed, string? browserId = null, string? guestRef = null) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), new CdpTraitTarget(browserId, guestRef), traits, removed);
}
