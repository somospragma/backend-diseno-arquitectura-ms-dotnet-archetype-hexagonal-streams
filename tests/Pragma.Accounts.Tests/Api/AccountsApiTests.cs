using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Infrastructure.Api;

namespace Pragma.Accounts.Tests.Api;

public sealed record AccountPage(List<AccountResponse> Items, string? NextCursor);

public sealed class AccountsApiTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private const string Base = AccountEndpoints.BasePath;
    private readonly HttpClient _client = factory.OwnerClient();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Create_Valid_Returns201WithLocationETagAndMaskedEmail()
    {
        var response = await _client.PostAsJsonAsync(Base, NewAccount(), _ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AccountResponse>(_ct);
        Assert.NotNull(body);
        Assert.Equal($"{Base}/{body.Id}", response.Headers.Location!.ToString());
        Assert.Equal("\"1\"", response.Headers.ETag!.Tag);
        Assert.Equal("a***@example.com", body.Email);
        Assert.Equal(AccountStatusNames.Active, body.Status);
        Assert.Equal(7, Guid.Parse(body.Id).Version);
    }

    [Fact]
    public async Task Create_Invalid_Returns400ValidationProblemWithCode()
    {
        var response = await _client.PostAsJsonAsync(Base, new AccountRequest("", "not-an-email", "SAVINGS", -1m), _ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = await ReadJson(response);
        Assert.Equal(ErrorCatalog.ValidationError.Code, problem.RootElement.GetProperty("code").GetString());
        var errors = problem.RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty("holderName", out _));
        Assert.True(errors.TryGetProperty("email", out _));
        Assert.True(errors.TryGetProperty("balance", out _));
    }

    [Fact]
    public async Task Create_InvalidStatus_Returns400() =>
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Base, NewAccount() with { Status = "CLOSED" }, _ct)).StatusCode);

    [Fact]
    public async Task Create_BalanceWithTooManyDecimals_Returns400() =>
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Base, NewAccount() with { Balance = 1.23456m }, _ct)).StatusCode);

    [Fact]
    public async Task Create_MalformedJson_Returns400Problem()
    {
        using var content = new StringContent("{ not json", Encoding.UTF8, "application/json");

        var response = await _client.PostAsync(Base, content, _ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = await ReadJson(response);
        Assert.Equal(ErrorCatalog.ValidationError.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Create_OversizedBody_IsRejected()
    {
        using var content = new StringContent(new string('x', (int)ApiServiceCollectionExtensions.MaxRequestBodyBytes + 1024), Encoding.UTF8, "application/json");

        var response = await _client.PostAsync(Base, content, _ct);

        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Get_Existing_Returns200WithETag()
    {
        var id = await CreateAsync();

        var response = await _client.GetAsync($"{Base}/{id}", _ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(id, (await response.Content.ReadFromJsonAsync<AccountResponse>(_ct))?.Id);
        Assert.Equal("\"1\"", response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Get_Missing_Returns404ProblemWithCodeAndCorrelationId()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}/does-not-exist").WithHeader("X-Correlation-Id", "test-correlation-0001");

        var response = await _client.SendAsync(request, _ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("test-correlation-0001", response.Headers.GetValues("X-Correlation-Id").Single());
        using var problem = await ReadJson(response);
        Assert.Equal(ErrorCatalog.AccountNotFound.Code, problem.RootElement.GetProperty("code").GetString());
        Assert.Equal("test-correlation-0001", problem.RootElement.GetProperty("correlationId").GetString());
    }

    [Theory]
    [InlineData("..%2Fetc%2Fpasswd")]
    [InlineData("a%3Bdrop")]
    [InlineData("%3Cscript%3E")]
    public async Task Get_MalformedId_LooksLikeMissing(string id) =>
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"{Base}/{id}", _ct)).StatusCode);

    [Fact]
    public async Task InvalidCorrelationId_IsReplaced()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}?limit=1").WithHeader("X-Correlation-Id", "bad id with spaces");

        var response = await _client.SendAsync(request, _ct);

        var returned = response.Headers.GetValues("X-Correlation-Id").Single();
        Assert.NotEqual("bad id with spaces", returned);
        Assert.True(Guid.TryParse(returned, out _));
    }

    [Fact]
    public async Task Put_WithMatchingETag_ReplacesAndReturnsNewETag()
    {
        var (id, etag) = await CreateWithETagAsync();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{Base}/{id}") { Content = JsonContent.Create(NewAccount() with { HolderName = "Reemplazo Total" }) }.WithIfMatch(etag);

        var response = await _client.SendAsync(request, _ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Reemplazo Total", (await response.Content.ReadFromJsonAsync<AccountResponse>(_ct))!.HolderName);
        Assert.Equal("\"2\"", response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Put_WithoutIfMatch_Returns428()
    {
        var (id, _) = await CreateWithETagAsync();

        var response = await _client.PutAsJsonAsync($"{Base}/{id}", NewAccount(), _ct);

        Assert.Equal(HttpStatusCode.PreconditionRequired, response.StatusCode);
        using var problem = await ReadJson(response);
        Assert.Equal(ErrorCatalog.PreconditionRequired.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Put_WithStaleETag_Returns412_AndTheAccountIsUntouched()
    {
        var (id, etag) = await CreateWithETagAsync();
        await SendWithETagAsync(HttpMethod.Put, id, etag, NewAccount() with { HolderName = "Primera Version" });

        var stale = await SendWithETagAsync(HttpMethod.Put, id, etag, NewAccount() with { HolderName = "Segunda Version" });

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var problem = await ReadJson(stale);
        Assert.Equal(ErrorCatalog.PreconditionFailed.Code, problem.RootElement.GetProperty("code").GetString());
        Assert.Equal("Primera Version", (await _client.GetFromJsonAsync<AccountResponse>($"{Base}/{id}", _ct))!.HolderName);
    }

    [Fact]
    public async Task Put_WithMalformedIfMatch_Returns412()
    {
        var (id, _) = await CreateWithETagAsync();

        var response = await SendWithETagAsync(HttpMethod.Put, id, "\"not-a-number\"", NewAccount());

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
    }

    [Fact]
    public async Task ConcurrentUpdatesWithTheSameETag_OnlyOneSucceeds()
    {
        var (id, etag) = await CreateWithETagAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            SendWithETagAsync(HttpMethod.Put, id, etag, NewAccount() with { HolderName = $"Concurrent Writer {Letters(i)}" })));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.PreconditionFailed));
    }

    [Fact]
    public async Task Put_Invalid_Returns400()
    {
        var (id, etag) = await CreateWithETagAsync();

        var response = await SendWithETagAsync(HttpMethod.Put, id, etag, new AccountRequest(null, null, null, null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Patch_UpdatesOnlyGivenFields_AndRequiresIfMatch()
    {
        var (id, etag) = await CreateWithETagAsync();
        var withoutHeader = await _client.PatchAsJsonAsync($"{Base}/{id}", new AccountPatchRequest(null, null, null, 999m, null), _ct);
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"{Base}/{id}") { Content = JsonContent.Create(new AccountPatchRequest(null, null, null, 999m, null)) }.WithIfMatch(etag);

        var response = await _client.SendAsync(request, _ct);

        Assert.Equal(HttpStatusCode.PreconditionRequired, withoutHeader.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AccountResponse>(_ct);
        Assert.Equal(999m, body!.Balance);
        Assert.Equal("Ana Perez", body.HolderName);
        Assert.Equal("\"2\"", response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Patch_Invalid_Returns400()
    {
        var (id, etag) = await CreateWithETagAsync();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"{Base}/{id}")
        {
            Content = JsonContent.Create(new AccountPatchRequest("<script>", "bad", "lower", -5m, "NOPE")),
        }.WithIfMatch(etag);

        var response = await _client.SendAsync(request, _ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = await ReadJson(response);
        Assert.Equal(5, problem.RootElement.GetProperty("errors").EnumerateObject().Count());
    }

    [Fact]
    public async Task Delete_AsAdmin_SoftDeletesAndTheAccountDisappears()
    {
        var id = await CreateAsync();
        var admin = factory.AdminClient();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{Base}/{id}", _ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"{Base}/{id}", _ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"{Base}/{id}", _ct)).StatusCode);
        var row = await factory.WithDbAsync(db => db.Accounts.IgnoreQueryFilters().SingleAsync(a => a.Id == id, _ct));
        Assert.NotNull(row.DeletedAt);
    }

    [Fact]
    public async Task Delete_WithStaleIfMatch_Returns412()
    {
        var id = await CreateAsync();
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{Base}/{id}").WithIfMatch("\"99\"");

        var response = await factory.AdminClient().SendAsync(request, _ct);

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
    }

    [Fact]
    public async Task Query_SearchesWithBody_AndRejectsInjectionPayloads()
    {
        await CreateAsync();

        var ok = await SearchAsync(new AccountSearchRequest(AccountStatusNames.Active, null, null));
        var bad = await SearchAsync(new AccountSearchRequest("NOPE", "lower", "'; DROP TABLE accounts;--"));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var page = await ok.Content.ReadFromJsonAsync<AccountPage>(_ct);
        Assert.All(page!.Items, a => Assert.Equal(AccountStatusNames.Active, a.Status));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using var problem = await ReadJson(bad);
        Assert.Equal(3, problem.RootElement.GetProperty("errors").EnumerateObject().Count());
    }

    [Fact]
    public async Task Query_ByHolderName_FindsOnlyMatches()
    {
        var unique = $"Zacarias {Letters(Random.Shared.Next(0, 17575))}";
        await _client.PostAsJsonAsync(Base, NewAccount() with { HolderName = unique }, _ct);
        await CreateAsync();

        var response = await SearchAsync(new AccountSearchRequest(null, null, "Zacarias"));

        var page = await response.Content.ReadFromJsonAsync<AccountPage>(_ct);
        Assert.Contains(page!.Items, a => a.HolderName == unique);
        Assert.All(page.Items, a => Assert.Contains("Zacarias", a.HolderName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreditScore_ReturnsScore_ForTheOwner()
    {
        var id = await CreateAsync();
        factory.CreditScores.GetAsync(id, Arg.Any<CancellationToken>()).Returns(new CreditScore(id, 680, "B"));

        var score = await _client.GetFromJsonAsync<CreditScoreResponse>($"{Base}/{id}/credit-score", _ct);

        Assert.Equal(680, score!.Score);
    }

    [Fact]
    public async Task CreditScore_ProviderDown_Returns503()
    {
        var id = await CreateAsync();
        factory.CreditScores.GetAsync(id, Arg.Any<CancellationToken>()).ThrowsAsync(new TechnicalException(ErrorCatalog.CreditScoreUnavailable));

        var response = await _client.GetAsync($"{Base}/{id}/credit-score", _ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var problem = await ReadJson(response);
        Assert.Equal(ErrorCatalog.CreditScoreUnavailable.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task UnexpectedError_Returns500WithoutInternalDetails()
    {
        var id = await CreateAsync();
        factory.CreditScores.GetAsync(id, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("secret internal detail"));

        var response = await _client.GetAsync($"{Base}/{id}/credit-score", _ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(_ct);
        Assert.DoesNotContain("secret internal detail", body, StringComparison.Ordinal);
        Assert.Contains(ErrorCatalog.UnexpectedError.Code, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownRoute_Returns404Problem()
    {
        var response = await _client.GetAsync("/nope", _ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    private static string Letters(int number)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz";
        return new string([alphabet[number % 26], alphabet[(number / 26) % 26], alphabet[(number / 676) % 26]]);
    }

    private static AccountRequest NewAccount() => new("Ana Perez", "ana.perez@example.com", "SAVINGS", 100m);

    private async Task<string> CreateAsync() => (await CreateWithETagAsync()).Id;

    private async Task<(string Id, string ETag)> CreateWithETagAsync()
    {
        var response = await _client.PostAsJsonAsync(Base, NewAccount(), _ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<AccountResponse>(_ct);
        return (body!.Id, response.Headers.ETag!.ToString());
    }

    private async Task<HttpResponseMessage> SendWithETagAsync(HttpMethod method, string id, string etag, AccountRequest body)
    {
        using var request = new HttpRequestMessage(method, $"{Base}/{id}") { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await _client.SendAsync(request, _ct);
    }

    private async Task<HttpResponseMessage> SearchAsync(AccountSearchRequest body)
    {
        using var request = new HttpRequestMessage(new HttpMethod("QUERY"), $"{Base}/search?limit=50") { Content = JsonContent.Create(body) };
        return await _client.SendAsync(request, _ct);
    }

    private async Task<JsonDocument> ReadJson(HttpResponseMessage response) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(_ct), cancellationToken: _ct);
}
