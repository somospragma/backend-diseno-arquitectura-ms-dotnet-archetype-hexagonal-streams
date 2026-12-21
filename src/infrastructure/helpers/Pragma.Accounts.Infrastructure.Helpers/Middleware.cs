using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Pragma.Accounts.Infrastructure.Helpers;

/// <summary>
/// Propagates X-Correlation-Id: takes it from the request when valid or generates a new one,
/// adds it to the log scope and returns it in the response.
/// </summary>
public sealed partial class CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
{
    public const string HeaderName = "X-Correlation-Id";
    public const string ItemKey = "CorrelationId";

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var incoming = context.Request.Headers[HeaderName].ToString();

        // Only a bounded format is accepted: prevents log and header injection. The regex already rules out
        // line breaks; removing them explicitly also makes the sanitization visible to static analysis (CodeQL cs/log-forging).
        var correlationId = SafeId().IsMatch(incoming)
            ? incoming.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal)
            : Guid.NewGuid().ToString();
        context.Items[ItemKey] = correlationId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        using (logger.BeginScope(new Dictionary<string, object> { ["correlationId"] = correlationId }))
        {
            await next(context).ConfigureAwait(false);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9-]{8,64}$")]
    private static partial Regex SafeId();
}

/// <summary>Security headers for APIs (OWASP Secure Headers Project), including HSTS.</summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public const string StrictTransportSecurity = "max-age=31536000; includeSubDomains";
    public const string ApiContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";

    /// <summary>The Swagger UI needs its own scripts and styles; everything else stays locked down.</summary>
    public const string SwaggerContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var swaggerUi = context.Request.Path.StartsWithSegments("/swagger", StringComparison.OrdinalIgnoreCase);
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;

            // TLS is terminated by the platform in front of the container, so HSTS is emitted unconditionally.
            headers["Strict-Transport-Security"] = StrictTransportSecurity;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Content-Security-Policy"] = swaggerUi ? SwaggerContentSecurityPolicy : ApiContentSecurityPolicy;
            headers["Cache-Control"] = "no-store";
            return Task.CompletedTask;
        });
        return next(context);
    }
}

public static class HelpersApplicationBuilderExtensions
{
    public static IApplicationBuilder UsePragmaHelpers(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<CorrelationIdMiddleware>().UseMiddleware<SecurityHeadersMiddleware>();
    }
}
