using Memorith.Api.Authentication;
using Memorith.Api.Events;
using Microsoft.OpenApi;

namespace Memorith.Api.OpenApi;

/// <summary>The OpenAPI document (<c>/openapi/v1.json</c>): API key security scheme and the event batch body.</summary>
public static class OpenApiSetup
{
    public static IServiceCollection AddMemorithOpenApi(this IServiceCollection services) =>
        services.AddOpenApi("v1", options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Memorith API";
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes[ApiKeyDefaults.Scheme] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey,
                    In = ParameterLocation.Header,
                    Name = ApiKeyDefaults.HeaderName,
                    Description = "API key of a client (tenant and scopes come from the key). Authorization: Bearer <key> also works.",
                };
                document.Security ??= [];
                document.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference(ApiKeyDefaults.Scheme, document)] = [],
                });
                return Task.CompletedTask;
            });

            // EventBatch has a custom converter (object or array), so describe it as oneOf.
            options.AddSchemaTransformer(async (schema, context, cancellationToken) =>
            {
                if (context.JsonTypeInfo.Type != typeof(EventBatch))
                {
                    return;
                }

                var single = await context.GetOrCreateSchemaAsync(typeof(EventRequest), null, cancellationToken).ConfigureAwait(false);
                schema.Type = null;
                schema.Properties?.Clear();
                schema.Description = "One event, or an array of events.";
                schema.OneOf =
                [
                    single,
                    new OpenApiSchema { Type = JsonSchemaType.Array, Items = single },
                ];
            });
        });
}
