using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FeatureManagement;
using Microsoft.OpenApi;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.Api;

public static class ApiServiceCollectionExtensions
{
    /// <summary>Limit of the request body size, to prevent memory abuse.</summary>
    public const long MaxRequestBodyBytes = 64 * 1024;

    public const string OpenApiDocumentName = "v1";

    /// <summary>
    /// ProblemDetails (RFC 7807), domain exception handler, security (Entra ID, authorization, CORS, rate limiting),
    /// feature flags and the OpenAPI document.
    /// </summary>
    public static IServiceCollection AddAccountsApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
        {
            context.ProblemDetails.Extensions.TryAdd("traceId", context.HttpContext.TraceIdentifier);
            var code = context.ProblemDetails.Status switch
            {
                StatusCodes.Status401Unauthorized => ErrorCatalog.Unauthorized.Code,
                StatusCodes.Status403Forbidden => ErrorCatalog.Forbidden.Code,
                _ => null,
            };
            if (code is not null)
            {
                context.ProblemDetails.Extensions.TryAdd("code", code);
            }
        });

        // Binding errors (malformed JSON, oversized body) go through the same handler.
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        services.AddExceptionHandler<DomainExceptionHandler>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IdempotencyEndpointFilter>();
        services.AddFeatureManagement();
        services.AddAccountsSecurity(configuration);
        services.AddOptions<ApiDocsOptions>().BindConfiguration(ApiDocsOptions.Section);

        if (configuration.GetValue<bool>("ForwardedHeaders:Enabled"))
        {
            // Only enable behind a trusted ingress: it makes the client address come from X-Forwarded-For.
            services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
            });
        }

        services.AddAccountsOpenApi();
        return services;
    }

    /// <summary>
    /// Request pipeline. The order matters: correlation and security headers first, then error handling, routing,
    /// CORS (answers preflight), rate limiting (before token validation, to protect it), authentication and authorization.
    /// </summary>
    public static WebApplication UseAccountsApiPipeline(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Configuration.GetValue<bool>("ForwardedHeaders:Enabled"))
        {
            app.UseForwardedHeaders();
        }

        app.UsePragmaHelpers();
        app.UseAccountsApiErrors();
        // Swagger UI answers before authorization: the fallback policy would otherwise protect its static files.
        if (app.Configuration.GetValue<bool>($"{ApiDocsOptions.Section}:Enabled"))
        {
            app.UseSwaggerUI(options =>
            {
                options.RoutePrefix = "swagger";
                options.SwaggerEndpoint($"/openapi/{OpenApiDocumentName}.json", "Pragma Accounts API v1");
            });
        }
        app.UseRouting();
        app.UseCors();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();

        return app;
    }

    /// <summary>Health checks (anonymous, no rate limit) and, when enabled by configuration, the OpenAPI document.</summary>
    public static WebApplication MapAccountsPlatformEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous().DisableRateLimiting();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") })
            .AllowAnonymous()
            .DisableRateLimiting();
        if (app.Configuration.GetValue<bool>($"{ApiDocsOptions.Section}:Enabled"))
        {
            app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous().DisableRateLimiting();
        }

        return app;
    }

    /// <summary>Pipeline of errors: exceptions and body-less status codes become ProblemDetails.</summary>
    public static WebApplication UseAccountsApiErrors(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        return app;
    }
}
