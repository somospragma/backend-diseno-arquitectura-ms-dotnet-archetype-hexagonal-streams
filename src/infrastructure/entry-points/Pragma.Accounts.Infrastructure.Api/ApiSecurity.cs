using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>Microsoft Entra ID settings. Tokens are validated for issuer, audience and lifetime.</summary>
public sealed class AzureAdOptions
{
    public const string Section = "AzureAd";

    public string Instance { get; set; } = "https://login.microsoftonline.com/";

    [Required(AllowEmptyStrings = false)]
    public string TenantId { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ClientId { get; set; } = string.Empty;

    /// <summary>Accepted audience. Defaults to <c>api://{ClientId}</c> when empty.</summary>
    public string? Audience { get; set; }
}

/// <summary>Explicit allowed origins for browser clients. An empty list disables cross-origin access.</summary>
public sealed class CorsSettings
{
    public const string Section = "Cors";

    public string[] AllowedOrigins { get; set; } = [];
}

public sealed class RateLimitSettings
{
    public const string Section = "RateLimiting";

    /// <summary>Requests allowed per client address in each window.</summary>
    [Range(1, 1_000_000)]
    public int PermitLimit { get; set; } = 100;

    [Range(1, 3600)]
    public int WindowSeconds { get; set; } = 60;

    /// <summary>Concurrent Server-Sent Events connections allowed per client address.</summary>
    [Range(1, 10_000)]
    public int StreamConcurrency { get; set; } = 5;
}

/// <summary>Publishing of the OpenAPI document and the Swagger UI (enabled per environment through configuration).</summary>
public sealed class ApiDocsOptions
{
    public const string Section = "OpenApi";

    public bool Enabled { get; set; }
}

public static class AccountsSecurity
{
    public const string AdminRole = "Accounts.Admin";
    public const string AdminPolicy = "AccountsAdmin";
    public const string CorsPolicy = "AccountsCors";
    public const string ApiRateLimit = "api";
    public const string StreamRateLimit = "stream";
}

/// <summary>Maps the authenticated principal (Entra ID token) to the identity the domain understands.</summary>
public static class CallerIdentityFactory
{
    private const string ObjectIdClaim = "oid";
    private const string ObjectIdLongClaim = "http://schemas.microsoft.com/identity/claims/objectidentifier";

    public static CallerIdentity From(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var subject = user.FindFirstValue(ObjectIdClaim)
            ?? user.FindFirstValue(ObjectIdLongClaim)
            ?? user.FindFirstValue("sub")
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new UnauthorizedAccessException("The token has no subject claim");
        }

        return new CallerIdentity(subject, user.IsInRole(AccountsSecurity.AdminRole));
    }
}

internal sealed class CorsSettingsValidator : IValidateOptions<CorsSettings>
{
    public ValidateOptionsResult Validate(string? name, CorsSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);
        foreach (var origin in options.AllowedOrigins)
        {
            if (origin.Contains('*', StringComparison.Ordinal) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || uri.PathAndQuery != "/")
            {
                return ValidateOptionsResult.Fail($"Cors:AllowedOrigins entry '{origin}' must be an explicit origin (scheme://host[:port]); wildcards are not allowed");
            }
        }

        return ValidateOptionsResult.Success;
    }
}

public static class SecurityServiceCollectionExtensions
{
    /// <summary>
    /// Authentication (Microsoft Entra ID, JWT Bearer), deny-by-default authorization, App Role policy, CORS and rate limiting.
    /// </summary>
    public static IServiceCollection AddAccountsSecurity(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<AzureAdOptions>().BindConfiguration(AzureAdOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<CorsSettings>().BindConfiguration(CorsSettings.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<CorsSettings>, CorsSettingsValidator>();
        services.AddOptions<RateLimitSettings>().BindConfiguration(RateLimitSettings.Section).ValidateDataAnnotations().ValidateOnStart();
        return services.AddEntraIdAuthentication(configuration).AddCorsPolicy().AddRateLimitPolicies();
    }

    private static IServiceCollection AddEntraIdAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthentication(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme)
            .AddMicrosoftIdentityWebApi(configuration.GetSection(AzureAdOptions.Section));
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(AccountsSecurity.AdminPolicy, policy => policy.RequireRole(AccountsSecurity.AdminRole));
        return services;
    }

    private static IServiceCollection AddCorsPolicy(this IServiceCollection services)
    {
        services.AddCors();
        services.AddOptions<Microsoft.AspNetCore.Cors.Infrastructure.CorsOptions>()
            .Configure<IOptions<CorsSettings>>((cors, settings) => cors.AddPolicy(AccountsSecurity.CorsPolicy, policy => policy
                .WithOrigins(settings.Value.AllowedOrigins)
                .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "QUERY")
                .WithHeaders("Authorization", "Content-Type", "If-Match", "Idempotency-Key", "X-Correlation-Id")
                .WithExposedHeaders("ETag", "Location", "X-Correlation-Id", "Idempotent-Replayed", "Retry-After")
                .SetPreflightMaxAge(TimeSpan.FromMinutes(10))));
        return services;
    }

    private static IServiceCollection AddRateLimitPolicies(this IServiceCollection services)
    {
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(AccountsSecurity.ApiRateLimit, context =>
            {
                var settings = context.RequestServices.GetRequiredService<IOptions<RateLimitSettings>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(ClientKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = settings.PermitLimit,
                    Window = TimeSpan.FromSeconds(settings.WindowSeconds),
                    QueueLimit = 0,
                });
            });
            limiter.AddPolicy(AccountsSecurity.StreamRateLimit, context =>
            {
                var settings = context.RequestServices.GetRequiredService<IOptions<RateLimitSettings>>().Value;
                return RateLimitPartition.GetConcurrencyLimiter(ClientKey(context), _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = settings.StreamConcurrency,
                    QueueLimit = 0,
                });
            });
            limiter.OnRejected = WriteRejectionAsync;
        });
        return services;
    }

    private static async ValueTask WriteRejectionAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var response = context.HttpContext.Response;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        response.StatusCode = StatusCodes.Status429TooManyRequests;
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = ErrorCatalog.TooManyRequests.DefaultMessage,
            Instance = context.HttpContext.Request.Path,
        };
        problem.Extensions["code"] = ErrorCatalog.TooManyRequests.Code;
        await response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken).ConfigureAwait(false);
    }

    private static string ClientKey(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
