using Memorith.Admin.Commands;
using Memorith.Admin.Components;
using Memorith.Admin.Guests;
using Memorith.Admin.Identity;
using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Erasure;
using Memorith.Infrastructure.Intake;
using Memorith.Infrastructure.Memory;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

// Staff accounts, sign-in, roles and policies (ADR-0013). The store is the admin_identity schema, which only this
// process references.
builder.AddMemorithAdminIdentity();

// `Memorith.Admin migrate`: apply the admin identity migrations (and the optional first admin), then exit.
// The AppHost runs it as `admin-migrator` after `Memorith.Workers migrate`.
if (args is [MigrateCommand.Name, ..])
{
    return await MigrateCommand.RunAsync(builder.Build(), CommandConsole.System).ConfigureAwait(false);
}

// `Memorith.Admin seed-admin --user <name> [--role <role>]... [--password-stdin]`: create a staff account, then exit.
if (args is [SeedAdminCommand.Name, ..])
{
    return await SeedAdminCommand.RunAsync(builder.Build(), args, CommandConsole.System).ConfigureAwait(false);
}

builder.AddMemorithCaching();

// Guest data (architecture §10): read through MemorithDbContext; changes only through logged admin actions. Fact changes
// go through the fact writer's write cycle and the outbox, so Admin publishes like the API (it handles no messages).
builder.AddMemorithPersistence();
builder.AddMemorithMessaging(MessagingRole.PublishOnly);
builder.Services.AddMemorithAi(builder.Configuration);
builder.Services.AddMemorithFactStore();
builder.Services.AddMemorithIdentity(builder.Configuration);
builder.Services.AddMemorithAdminGuests();

// The erasure button (PrivacyOfficer): marks the guest erasing and publishes GuestErased; the Workers erase (T5.1).
builder.Services.AddMemorithErasureRequests(builder.Configuration);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
// Health probes stay on plain http (orchestrators probe without TLS); everything else is redirected.
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase),
    branch => branch.UseHttpsRedirection());

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// Everything requires a signed-in staff member (fallback policy) except what is marked anonymous here and the
// login, two-factor, access-denied, error and not-found pages.
app.MapDefaultEndpoints();
app.MapStaticAssets().AllowAnonymous();
app.MapAccountEndpoints();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

await app.RunAsync().ConfigureAwait(false);
return 0;
