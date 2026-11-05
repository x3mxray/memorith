using Memorith.Infrastructure.Caching;
using Memorith.Infrastructure.Messaging;
using Memorith.Infrastructure.Persistence;
using Memorith.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddMemorithCaching();
builder.AddMemorithPersistence();

// The API only publishes (through the outbox); handlers run in Memorith.Workers.
builder.AddMemorithMessaging(MessagingRole.PublishOnly);

var app = builder.Build();
app.MapDefaultEndpoints();

var v1 = app.MapGroup("/v1");
v1.MapGet("/", () => Results.Ok(new { service = "memorith-api" }));

app.Run();
