using Memorith.Api.Ask;
using Memorith.Api.Assistant;
using Memorith.Api.Authentication;
using Memorith.Api.Erasure;
using Memorith.Api.Events;
using Memorith.Api.Insights;
using Memorith.Api.Memory;
using Memorith.Api.OpenApi;
using Memorith.Api.RateLimiting;
using Memorith.Api.Recommendations;
using Memorith.Core.Access;
using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Intake;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.Infrastructure.Recommendations;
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

// One policy per scope, named after it: RequireAuthorization(ApiScopes.X). A missing scope is 403.
var authorization = builder.Services.AddAuthorizationBuilder();
foreach (var scope in ApiScopes.All)
{
    authorization.AddPolicy(scope, policy => policy
        .AddAuthenticationSchemes(ApiKeyDefaults.Scheme)
        .RequireAuthenticatedUser()
        .RequireClaim(ApiKeyDefaults.ScopeClaim, scope));
}

builder.Services.AddMemorithRateLimiting(builder.Configuration);

builder.Services.AddMemorithConsent(builder.Configuration);
builder.Services.AddMemorithIdentity(builder.Configuration);
builder.Services.AddMemorithEvents(builder.Configuration);
builder.Services.AddMemorithMemoryApi(builder.Configuration);

// GDPR erasure (T5.1): marks the guest erasing and publishes GuestErased; the Workers erase.
builder.Services.AddMemorithErasureApi(builder.Configuration);

// The conversation path: the visitor's turn through the event intake, the reply from the Assistant role (never the read path).
builder.Services.AddMemorithAssistant(builder.Configuration);

// Ask: a question answered from the catalog through the Ask role (stateless unless a guest with consent is given).
builder.Services.AddMemorithAsk(builder.Configuration);

// Memory insights (T4d.9): guest counts per trait value, never below Insights:MinGroupSize, for the Memorith MCP server.
builder.Services.AddMemorithInsightsApi(builder.Configuration);

// The read path: the engine (inline compute on a session-cache miss, no LLM), the session cache and the live re-check.
builder.AddMemorithRecommendations();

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
v1.MapMemory();
v1.MapErasure();
v1.MapRecommendations();
v1.MapAssistant();
v1.MapAsk();
v1.MapInsights();

app.Run();

/// <summary>Entry point; public so integration tests can host the API with <c>WebApplicationFactory</c>.</summary>
public partial class Program;
