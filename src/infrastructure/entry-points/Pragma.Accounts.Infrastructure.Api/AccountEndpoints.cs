using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>
/// Account endpoints: GET, POST, PUT, PATCH, DELETE, the QUERY method (search with a body, IETF
/// httpbis-safe-method-w-body draft) and Server-Sent Events. Collections are serialized as streams from IAsyncEnumerable.
/// Every endpoint requires authentication (deny by default); DELETE additionally requires the Accounts.Admin App Role.
/// </summary>
public static class AccountEndpoints
{
    public const string BasePath = "/api/v1/accounts";

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var group = routes.MapGroup(BasePath)
            .WithTags("Accounts")
            .RequireAuthorization()
            .RequireRateLimiting(AccountsSecurity.ApiRateLimit)
            .RequireCors(AccountsSecurity.CorsPolicy);

        group.MapAccountQueries();
        MapAccountCommands(group);
        return routes;
    }

    private static void MapAccountCommands(RouteGroupBuilder group)
    {
        group.MapGet("/{id}", FindByIdAsync).WithName("GetAccount").ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/", CreateAsync).WithName("CreateAccount")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .AddEndpointFilter<IdempotencyEndpointFilter>();
        group.MapPut("/{id}", UpdateAsync).WithName("UpdateAccount")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
        group.MapPatch("/{id}", PatchAsync).WithName("PatchAccount")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
        group.MapDelete("/{id}", DeleteAsync).WithName("DeleteAccount")
            .RequireAuthorization(AccountsSecurity.AdminPolicy)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        group.MapGet("/{id}/credit-score", CreditScoreAsync).WithName("GetCreditScore")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .AddEndpointFilter(new FeatureGateFilter(AccountFeatures.CreditScore));
    }

    internal static async Task<Ok<AccountResponse>> FindByIdAsync(
        string id,
        HttpContext http,
        ClaimsPrincipal user,
        [FromServices] GetAccountUseCase useCase,
        CancellationToken ct)
    {
        var account = await useCase.ExecuteAsync(RouteId(id), CallerIdentityFactory.From(user), ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETagHeader.Format(account.Version);
        return TypedResults.Ok(AccountRestMapper.ToResponse(account));
    }

    internal static async Task<Results<Created<AccountResponse>, ValidationProblem>> CreateAsync(
        [FromBody] AccountRequest request,
        HttpContext http,
        ClaimsPrincipal user,
        [FromServices] CreateAccountUseCase useCase,
        [FromServices] AccountsMetrics metrics,
        [FromServices] ILogger<AccountAuditCategory> logger,
        CancellationToken ct)
    {
        if (!RequestValidator.TryBuildCommand(request, out var command, out var errors))
        {
            return Validation(errors);
        }

        var created = await useCase.ExecuteAsync(command!, CallerIdentityFactory.From(user), ct).ConfigureAwait(false);
        metrics.AccountCreated(created.AccountType.Value);
        AccountAudit.Created(logger, created.Id.Value, created.HolderName.Value);
        http.Response.Headers.ETag = ETagHeader.Format(created.Version);
        return TypedResults.Created($"{BasePath}/{created.Id.Value}", AccountRestMapper.ToResponse(created));
    }

    internal static async Task<Results<Ok<AccountResponse>, ValidationProblem>> UpdateAsync(
        string id,
        [FromBody] AccountRequest request,
        HttpContext http,
        ClaimsPrincipal user,
        [FromServices] UpdateAccountUseCase useCase,
        CancellationToken ct)
    {
        var expectedVersion = ETagHeader.Require(http.Request);
        if (!RequestValidator.TryBuildReplacement(request, out var command, out var errors))
        {
            return Validation(errors);
        }

        var updated = await useCase.ExecuteAsync(RouteId(id), command!, expectedVersion, CallerIdentityFactory.From(user), ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETagHeader.Format(updated.Version);
        return TypedResults.Ok(AccountRestMapper.ToResponse(updated));
    }

    internal static async Task<Results<Ok<AccountResponse>, ValidationProblem>> PatchAsync(
        string id,
        [FromBody] AccountPatchRequest request,
        HttpContext http,
        ClaimsPrincipal user,
        [FromServices] PatchAccountUseCase useCase,
        CancellationToken ct)
    {
        var expectedVersion = ETagHeader.Require(http.Request);
        var errors = RequestValidator.Validate(request);
        if (errors.Count > 0)
        {
            return Validation(errors);
        }

        var patched = await useCase.ExecuteAsync(RouteId(id), AccountRestMapper.ToDomain(request), expectedVersion, CallerIdentityFactory.From(user), ct)
            .ConfigureAwait(false);
        http.Response.Headers.ETag = ETagHeader.Format(patched.Version);
        return TypedResults.Ok(AccountRestMapper.ToResponse(patched));
    }

    internal static async Task<NoContent> DeleteAsync(
        string id,
        HttpContext http,
        ClaimsPrincipal user,
        [FromServices] DeleteAccountUseCase useCase,
        CancellationToken ct)
    {
        await useCase.ExecuteAsync(RouteId(id), ETagHeader.Read(http.Request), CallerIdentityFactory.From(user), ct).ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    internal static async Task<Ok<CreditScoreResponse>> CreditScoreAsync(
        string id,
        ClaimsPrincipal user,
        [FromServices] GetCreditScoreUseCase useCase,
        CancellationToken ct)
    {
        var score = await useCase.ExecuteAsync(RouteId(id), CallerIdentityFactory.From(user), ct).ConfigureAwait(false);
        return TypedResults.Ok(AccountRestMapper.ToResponse(score));
    }

    /// <summary>A malformed id can never exist: it is reported exactly like a missing account.</summary>
    private static AccountId RouteId(string id) =>
        AccountId.TryParse(id, out var accountId) ? accountId : throw new AccountNotFoundException(id);

    internal static ValidationProblem Validation(Dictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(
            errors,
            title: ErrorCatalog.ValidationError.DefaultMessage,
            extensions: new Dictionary<string, object?> { ["code"] = ErrorCatalog.ValidationError.Code });
}

/// <summary>Logger category of the audit messages.</summary>
public sealed class AccountAuditCategory;

/// <summary>Audit log messages. Personal data parameters are classified so the redaction pipeline erases them.</summary>
public static partial class AccountAudit
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} opened for holder {HolderName}")]
    public static partial void Created(ILogger logger, string accountId, [PiiData] string holderName);
}
