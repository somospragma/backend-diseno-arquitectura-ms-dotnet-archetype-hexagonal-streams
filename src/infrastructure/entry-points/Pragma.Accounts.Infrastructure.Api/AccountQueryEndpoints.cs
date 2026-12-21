using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>Collection endpoints: keyset-paginated listing, the QUERY search and the live event stream.</summary>
internal static class AccountQueryEndpoints
{
    private const int DefaultLimit = 20;

    public static RouteGroupBuilder MapAccountQueries(this RouteGroupBuilder group)
    {
        group.MapGet("/", List).WithName("ListAccounts").ProducesProblem(StatusCodes.Status400BadRequest);

        // The literal segment "events" takes precedence over "/{id}" in routing.
        group.MapGet("/events", Events).WithName("StreamAccountEvents")
            .Produces<AccountEventResponse>(StatusCodes.Status200OK, "text/event-stream")
            .RequireRateLimiting(AccountsSecurity.StreamRateLimit)
            .AddEndpointFilter(new FeatureGateFilter(AccountFeatures.EventStream));
        group.MapMethods("/search", ["QUERY"], Search).WithName("SearchAccounts").ProducesValidationProblem();
        return group;
    }

    internal static Results<Ok<AccountPageResponse>, ValidationProblem> List(
        ClaimsPrincipal user,
        [FromServices] ListAccountsUseCase useCase,
        CancellationToken ct,
        [FromQuery] int limit = DefaultLimit,
        [FromQuery] string? cursor = null)
    {
        if (!PageCursor.TryDecode(cursor, out var after))
        {
            return InvalidCursor();
        }

        var pageSize = PageLimits.Clamp(limit);
        var accounts = useCase.ExecuteAsync(CallerIdentityFactory.From(user), after, pageSize, ct);
        return TypedResults.Ok(new AccountPageResponse(accounts.Select(AccountRestMapper.ToResponse), pageSize));
    }

    /// <summary>Live domain events (text/event-stream), optionally filtered by account. Callers only see events of their own accounts.</summary>
    internal static ServerSentEventsResult<AccountEventResponse> Events(
        HttpContext http,
        ClaimsPrincipal user,
        [FromServices] StreamAccountEventsUseCase useCase,
        CancellationToken ct,
        [FromQuery] string? accountId = null) =>
        TypedResults.ServerSentEvents(
            SubscribeThenFlushAsync(
                http,
                useCase.ExecuteAsync(CallerIdentityFactory.From(user), accountId, ct).Select(AccountRestMapper.ToResponse),
                ct),
            eventType: "account-event");

    /// <summary>
    /// Registers the subscription and then sends the headers. Without this the response would not start until the
    /// first event (the client could not confirm the connection) and, in this order, no event after the
    /// connection is lost.
    /// </summary>
    private static async IAsyncEnumerable<T> SubscribeThenFlushAsync<T>(
        HttpContext http,
        IAsyncEnumerable<T> source,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var events = source.GetAsyncEnumerator(ct);
        await using (events.ConfigureAwait(false))
        {
            // MoveNextAsync runs synchronously until it waits on the channel: the subscription is already registered.
            var next = events.MoveNextAsync();
            await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            while (await next.ConfigureAwait(false))
            {
                yield return events.Current;
                next = events.MoveNextAsync();
            }
        }
    }

    internal static Results<Ok<AccountPageResponse>, ValidationProblem> Search(
        [FromBody] AccountSearchRequest request,
        ClaimsPrincipal user,
        [FromServices] SearchAccountsUseCase useCase,
        CancellationToken ct,
        [FromQuery] int limit = DefaultLimit,
        [FromQuery] string? cursor = null)
    {
        if (!RequestValidator.TryBuildCriteria(request, out var criteria, out var errors))
        {
            return AccountEndpoints.Validation(errors);
        }

        if (!PageCursor.TryDecode(cursor, out var after))
        {
            return InvalidCursor();
        }

        var pageSize = PageLimits.Clamp(limit);
        var accounts = useCase.ExecuteAsync(criteria!, CallerIdentityFactory.From(user), after, pageSize, ct);
        return TypedResults.Ok(new AccountPageResponse(accounts.Select(AccountRestMapper.ToResponse), pageSize));
    }

    private static ValidationProblem InvalidCursor() =>
        AccountEndpoints.Validation(new Dictionary<string, string[]> { ["cursor"] = ["is not a valid cursor"] });

}
