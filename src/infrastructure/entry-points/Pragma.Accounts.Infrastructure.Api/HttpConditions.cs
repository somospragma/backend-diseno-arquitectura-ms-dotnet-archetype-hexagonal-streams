using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FeatureManagement;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>ETag / If-Match handling for optimistic concurrency. The ETag is the account version, quoted.</summary>
public static class ETagHeader
{
    public static string Format(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    /// <summary>Reads the version from If-Match (strong or weak validator). 428 when absent, 412 when it cannot match.</summary>
    public static long Require(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Read(request) ?? throw new BusinessException(ErrorCatalog.PreconditionRequired);
    }

    public static long? Read(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Headers.TryGetValue("If-Match", out var values) || values.Count == 0)
        {
            return null;
        }

        var raw = values.ToString().Trim();
        if (raw.StartsWith("W/", StringComparison.Ordinal))
        {
            raw = raw[2..];
        }

        raw = raw.Trim('"');
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            ? version
            : throw new BusinessException(ErrorCatalog.PreconditionFailed);
    }
}

/// <summary>Feature flag gate (Microsoft.FeatureManagement): a disabled feature answers 404 as if the endpoint did not exist.</summary>
internal sealed class FeatureGateFilter(string feature) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var features = context.HttpContext.RequestServices.GetRequiredService<IFeatureManager>();
        if (!await features.IsEnabledAsync(feature).ConfigureAwait(false))
        {
            return TypedResults.NotFound();
        }

        return await next(context).ConfigureAwait(false);
    }
}

public static class AccountFeatures
{
    public const string EventStream = "AccountEventStream";
    public const string CreditScore = "CreditScoreLookup";
}

/// <summary>
/// Idempotency-Key support for POST. The first request runs and its response is stored; a retry with the same key and
/// payload gets the stored response; the same key with a different payload is rejected.
/// </summary>
internal sealed partial class IdempotencyEndpointFilter(IIdempotencyStore store, TimeProvider clock) : IEndpointFilter
{
    public const string HeaderName = "Idempotency-Key";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var http = context.HttpContext;
        if (!http.Request.Headers.TryGetValue(HeaderName, out var header))
        {
            return await next(context).ConfigureAwait(false);
        }

        var key = header.ToString();
        if (!ValidKey().IsMatch(key))
        {
            return InvalidKey();
        }

        var owner = CallerIdentityFactory.From(http.User).SubjectId;
        var begin = await store.BeginAsync(key, owner, Fingerprint(context), clock.GetUtcNow(), http.RequestAborted).ConfigureAwait(false);

        switch (begin.Outcome)
        {
            case IdempotencyOutcome.Replay when begin.Response is { } stored:
                return Replay(http, stored);
            case IdempotencyOutcome.InProgress:
                throw new BusinessException(ErrorCatalog.IdempotencyRequestInProgress);
            case IdempotencyOutcome.Mismatch:
                throw new BusinessException(ErrorCatalog.IdempotencyKeyReused);
            default:
                return await RunAndStoreAsync(context, next, key, owner).ConfigureAwait(false);
        }
    }

    private static string Fingerprint(EndpointFilterInvocationContext context)
    {
        var payload = context.Arguments.OfType<AccountRequest>().FirstOrDefault();
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload, Json)));
    }

    private static IResult Replay(HttpContext http, StoredResponse stored)
    {
        http.Response.Headers["Idempotent-Replayed"] = "true";
        if (stored.Location is not null)
        {
            http.Response.Headers.Location = stored.Location;
        }

        return Results.Text(stored.Body, "application/json", Encoding.UTF8, stored.StatusCode);
    }

    private static ValidationProblem InvalidKey() =>
        TypedResults.ValidationProblem(
            new Dictionary<string, string[]> { [HeaderName] = ["must be 8 to 64 letters, digits, hyphens or underscores"] },
            title: ErrorCatalog.ValidationError.DefaultMessage,
            extensions: new Dictionary<string, object?> { ["code"] = ErrorCatalog.ValidationError.Code });

    private async ValueTask<object?> RunAndStoreAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next, string key, string owner)
    {
        object? result;
        try
        {
            result = await next(context).ConfigureAwait(false);
        }
        catch
        {
            await store.AbandonAsync(key, owner, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        var inner = result is INestedHttpResult nested ? nested.Result : result;
        if (inner is Created<AccountResponse> created)
        {
            var body = JsonSerializer.Serialize(created.Value, Json);
            await store.CompleteAsync(key, owner, new StoredResponse(StatusCodes.Status201Created, body, created.Location), CancellationToken.None)
                .ConfigureAwait(false);
        }
        else
        {
            // Failed validation or any non-created outcome is not stored: the client may retry with the same key.
            await store.AbandonAsync(key, owner, CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial System.Text.RegularExpressions.Regex ValidKey();
}
