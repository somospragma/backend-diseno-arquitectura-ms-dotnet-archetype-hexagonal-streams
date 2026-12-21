using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Pragma.Accounts.Infrastructure.Api;

public static class OpenApiSetup
{
    /// <summary>OpenAPI 3.1 document of the API, with the Bearer security scheme.</summary>
    public static IServiceCollection AddAccountsOpenApi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOpenApi(ApiServiceCollectionExtensions.OpenApiDocumentName, options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new OpenApiInfo
                {
                    Title = "Pragma Accounts API (streams)",
                    Version = "1.0.0",
                    Description = "Accounts API. Collections are streamed; live events use Server-Sent Events (see docs/asyncapi.yaml).",
                };
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    Description = "Microsoft Entra ID access token",
                };
                document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", document)] = [] }];
                return Task.CompletedTask;
            });
        });
        return services;
    }
}
