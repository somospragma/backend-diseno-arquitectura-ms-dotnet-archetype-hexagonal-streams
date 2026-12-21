using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.UseCases.Accounts;

namespace Pragma.Accounts.Infrastructure.Api.Bian;

/// <summary>
/// BIAN v14 Current Account profile: exposes only the four operations of the CurrentAccountFacility control record
/// (Initiate, Update, Control, Retrieve) under <see cref="MountPrefix"/>. It reuses the security, rate limiting, CORS, error
/// handling (RFC 7807) and correlation id mechanisms of the REST entry point. The routes are not part of the REST OpenAPI document.
/// </summary>
public static class BianCurrentAccountEndpoints
{
    /// <summary>Mount prefix of the profile. The official path is the part after it (for example /CurrentAccount/Initiate).</summary>
    public const string MountPrefix = "/bian/v14";

    public static IEndpointRouteBuilder MapBianCurrentAccountEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var group = routes.MapGroup(MountPrefix + "/CurrentAccount")
            .WithTags("BIAN CurrentAccount")
            .ExcludeFromDescription()
            .RequireAuthorization()
            .RequireRateLimiting(AccountsSecurity.ApiRateLimit)
            .RequireCors(AccountsSecurity.CorsPolicy);
        group.MapPost("/Initiate", InitiateAsync).WithName("CurrentAccountFacility/Initiate");
        group.MapPut("/{currentaccountid}/Update", UpdateAsync).WithName("CurrentAccountFacility/Update");
        group.MapPut("/{currentaccountid}/Control", ControlAsync).WithName("CurrentAccountFacility/Control");
        group.MapGet("/{currentaccountid}/Retrieve", RetrieveAsync).WithName("CurrentAccountFacility/Retrieve");
        return routes;
    }

    internal static async Task<Ok<RetrieveCurrentAccountFacility>> InitiateAsync(
        [FromBody] InitiateCurrentAccountFacility body,
        ClaimsPrincipal user,
        [FromServices] CreateAccountUseCase useCase,
        CancellationToken ct)
    {
        var command = BianMapper.ToOpenCommand(body);
        var created = await useCase.ExecuteAsync(command, CallerIdentityFactory.From(user), ct).ConfigureAwait(false);
        return TypedResults.Ok(BianMapper.ToView(created));
    }

    internal static async Task<Ok<RetrieveCurrentAccountFacility>> UpdateAsync(
        string currentaccountid,
        [FromBody] UpdateCurrentAccountFacility body,
        HttpContext http,
        ClaimsPrincipal user,
        [FromServices] GetAccountUseCase reader,
        [FromServices] PatchAccountUseCase useCase,
        CancellationToken ct)
    {
        var patch = BianMapper.ToPatch(body);
        return TypedResults.Ok(await PatchAsync(currentaccountid, patch, http, user, reader, useCase, ct).ConfigureAwait(false));
    }

    internal static async Task<Ok<RetrieveCurrentAccountFacility>> ControlAsync(
        string currentaccountid,
        [FromBody] ControlCurrentAccountFacility body,
        HttpContext http,
        ClaimsPrincipal user,
        [FromServices] GetAccountUseCase reader,
        [FromServices] PatchAccountUseCase useCase,
        CancellationToken ct)
    {
        var patch = BianMapper.ToPatch(body);
        return TypedResults.Ok(await PatchAsync(currentaccountid, patch, http, user, reader, useCase, ct).ConfigureAwait(false));
    }

    internal static async Task<Ok<RetrieveCurrentAccountFacility>> RetrieveAsync(
        string currentaccountid,
        ClaimsPrincipal user,
        [FromServices] GetAccountUseCase useCase,
        CancellationToken ct)
    {
        var account = await useCase.ExecuteAsync(RouteId(currentaccountid), CallerIdentityFactory.From(user), ct).ConfigureAwait(false);
        return TypedResults.Ok(BianMapper.ToView(account));
    }

    /// <summary>
    /// Applies the patch. The If-Match header is honored when present; otherwise the current version is read first
    /// (the official contract has no precondition header, see docs/bian.md).
    /// </summary>
    private static async Task<RetrieveCurrentAccountFacility> PatchAsync(
        string currentaccountid,
        AccountPatch patch,
        HttpContext http,
        ClaimsPrincipal user,
        GetAccountUseCase reader,
        PatchAccountUseCase useCase,
        CancellationToken ct)
    {
        var id = RouteId(currentaccountid);
        var caller = CallerIdentityFactory.From(user);
        var expectedVersion = ETagHeader.Read(http.Request);
        if (expectedVersion is null)
        {
            expectedVersion = (await reader.ExecuteAsync(id, caller, ct).ConfigureAwait(false)).Version;
        }

        var patched = await useCase.ExecuteAsync(id, patch, expectedVersion.Value, caller, ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETagHeader.Format(patched.Version);
        return BianMapper.ToView(patched);
    }

    /// <summary>A malformed id can never exist: it is reported exactly like a missing account.</summary>
    private static AccountId RouteId(string id) =>
        AccountId.TryParse(id, out var accountId) ? accountId : throw new AccountNotFoundException(id);
}
