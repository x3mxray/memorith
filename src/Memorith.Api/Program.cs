using Memorith.Api.Authentication;
using Memorith.Api.Events;
using Memorith.Api.OpenApi;
using Memorith.Api.RateLimiting;
using Memorith.Core.Access;
using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Intake;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.ServiceDefaults;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddMemorithCaching();
builder.AddMemorithPersistence();

// The API only publishes (through the outbox); handlers run in Memorith.Workers.
builder.AddMemorithMessaging(MessagingRole.PublishOnly);

builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddProblemDetails();
builder.Services.AddMemorithOpenApi();

builder.Services.AddAuthentication(ApiKeyDefaults.Scheme)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyDefaults.Scheme, null);
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(ApiScopes.EventsWrite, policy => policy
        .AddAuthenticationSchemes(ApiKeyDefaults.Scheme)
        .RequireAuthenticatedUser()
        .RequireClaim(ApiKeyDefaults.ScopeClaim, ApiScopes.EventsWrite));
builder.Services.AddMemorithRateLimiting(builder.Configuration);

builder.Services.AddMemorithConsent(builder.Configuration);
builder.Services.AddMemorithEvents(builder.Configuration);

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapDefaultEndpoints();
app.MapOpenApi();

var v1 = app.MapGroup("/v1");
v1.MapGet("/", () => Results.Ok(new { service = "memorith-api" })).ExcludeFromDescription();
v1.MapEvents(builder.Configuration);

app.Run();

/// <summary>Entry point; public so integration tests can host the API with <c>WebApplicationFactory</c>.</summary>
public partial class Program;
