using Memorith.Core.Guests;
using Memorith.Infrastructure.Intake;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Memorith.Infrastructure.Tests.Intake;

public sealed class IdentityOptionsTests
{
    private static readonly Guid Tenant = Guid.Parse("0193b1d2-6a2e-7c3f-9d4e-5f6a7b8c9d0e");

    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddMemorithIdentity(configuration).BuildServiceProvider();
    }

    [Fact]
    public void Providers_come_from_configuration_and_a_tenant_can_replace_them()
    {
        using var services = Build(new()
        {
            ["Identity:Providers:email:Hash"] = "Sha256",
            ["Identity:Providers:membershipId:Hash"] = "None",
            ["Identity:Providers:ordercloud:DataMember"] = "ordercloudUserId",
            ["Identity:Providers:legacy:Enabled"] = "false",
            [$"Identity:Tenants:{Tenant}:Providers:loyalty:Hash"] = "Sha256",
        });
        var providers = services.GetRequiredService<IIdentityProviders>();

        var defaults = providers.Get(Guid.NewGuid());
        defaults.Providers.Select(p => p.Kind.Name).ShouldBe(["email", "membershipId", "ordercloud"]);
        defaults.TryGetProvider("ordercloud", out var ordercloud).ShouldBeTrue();
        ordercloud.DataMember.ShouldBe("ordercloudUserId");

        var own = providers.Get(Tenant);
        own.Providers.ShouldHaveSingleItem().ShouldBe(new IdentityProvider(new IdentityKind("loyalty"), IdentityHash.Sha256, null));
    }

    [Fact]
    public void Without_configuration_only_the_built_in_kinds_exist()
    {
        using var services = Build([]);

        services.GetRequiredService<IIdentityProviders>().Get(Tenant).GuestRefKindNames.ShouldBe(["browser_id", "cdp_guest_ref"]);
    }

    [Theory]
    [InlineData("Identity:Providers:email:Hash", "None", "must use Hash = Sha256")]
    [InlineData("Identity:Providers:browser_id:Hash", "None", "is built in")]
    [InlineData("Identity:Providers:member-id:Hash", "None", "a provider name is")]
    [InlineData("Identity:Tenants:skywings:Providers:email:Hash", "Sha256", "must be a tenant id")]
    public void Invalid_providers_fail_on_start(string key, string value, string message)
    {
        using var services = Build(new() { [key] = value });

        var error = Should.Throw<OptionsValidationException>(() => services.GetRequiredService<IOptions<IdentityOptions>>().Value);
        error.Message.ShouldContain(message);
    }
}
