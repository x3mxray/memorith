using Memorith.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var app = builder.Build();
app.MapDefaultEndpoints();

var v1 = app.MapGroup("/v1");
v1.MapGet("/", () => Results.Ok(new { service = "memorith-api" }));

app.Run();
