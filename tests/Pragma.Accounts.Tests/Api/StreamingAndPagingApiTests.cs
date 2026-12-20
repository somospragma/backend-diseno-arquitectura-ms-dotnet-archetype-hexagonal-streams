using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Infrastructure.Api;

namespace Pragma.Accounts.Tests.Api;

/// <summary>Keyset pagination over streamed collections and Server-Sent Events.</summary>
public sealed class StreamingAndPagingApiTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private const string Base = AccountEndpoints.BasePath;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AccountRequest NewAccount(string holder = "Ana Perez") => new(holder, "ana.perez@example.com", "SAVINGS", 100m);

    private async Task<string> CreateAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync(Base, NewAccount(), _ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountResponse>(_ct))!.Id;
    }

    [Fact]
    public async Task List_PaginatesWithAnOpaqueCursor_WithoutSkippingOrRepeatingItems()
    {
        var client = factory.ClientFor("pager-1");
        var created = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            created.Add(await CreateAsync(client));
        }

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var url = cursor is null ? $"{Base}?limit=3" : $"{Base}?limit=3&cursor={cursor}";
            var page = await client.GetFromJsonAsync<AccountPage>(url, _ct);
            seen.AddRange(page!.Items.Select(a => a.Id));
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(created.Order(StringComparer.Ordinal), seen);
        Assert.Equal(created.Count, seen.Distinct().Count());
        Assert.InRange(pages, 3, 4);
    }

    [Fact]
    public async Task List_PartialPage_HasNoNextCursor()
    {
        var client = factory.ClientFor("pager-2");
        await CreateAsync(client);

        var page = await client.GetFromJsonAsync<AccountPage>($"{Base}?limit=10", _ct);

        Assert.Single(page!.Items);
        Assert.Null(page.NextCursor);
    }

    [Theory]
    [InlineData("%%%")]
    [InlineData("bm90IHZhbGlkIQ")]
    public async Task List_WithInvalidCursor_Returns400(string cursor)
    {
        var response = await factory.OwnerClient().GetAsync($"{Base}?cursor={cursor}", _ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(100000)]
    public async Task List_ClampsTheLimit(int limit)
    {
        var response = await factory.OwnerClient().GetAsync($"{Base}?limit={limit}", _ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<AccountPage>(_ct))!.Items.Count <= PageLimitsMax);
    }

    private const int PageLimitsMax = 100;

    [Fact]
    public async Task Search_PaginatesWithTheSameCursorContract()
    {
        var client = factory.ClientFor("pager-3");
        for (var i = 0; i < 3; i++)
        {
            await CreateAsync(client);
        }

        using var first = new HttpRequestMessage(new HttpMethod("QUERY"), $"{Base}/search?limit=2") { Content = JsonContent.Create(new AccountSearchRequest("ACTIVE", null, null)) };
        var firstPage = await (await client.SendAsync(first, _ct)).Content.ReadFromJsonAsync<AccountPage>(_ct);
        using var second = new HttpRequestMessage(new HttpMethod("QUERY"), $"{Base}/search?limit=2&cursor={firstPage!.NextCursor}")
        {
            Content = JsonContent.Create(new AccountSearchRequest("ACTIVE", null, null)),
        };
        var secondPage = await (await client.SendAsync(second, _ct)).Content.ReadFromJsonAsync<AccountPage>(_ct);

        Assert.Equal(2, firstPage.Items.Count);
        Assert.NotNull(firstPage.NextCursor);
        Assert.Single(secondPage!.Items);
        Assert.Null(secondPage.NextCursor);
    }

    [Fact]
    public async Task Search_WithInvalidCursor_Returns400()
    {
        using var request = new HttpRequestMessage(new HttpMethod("QUERY"), $"{Base}/search?cursor=%25%25")
        {
            Content = JsonContent.Create(new AccountSearchRequest(null, null, null)),
        };

        Assert.Equal(HttpStatusCode.BadRequest, (await factory.OwnerClient().SendAsync(request, _ct)).StatusCode);
    }

    [Fact]
    public async Task Events_StreamsDomainEventsAsServerSentEvents_OfTheCallersAccountsOnly()
    {
        var owner = factory.ClientFor("sse-owner");
        var other = factory.ClientFor("sse-other");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var sse = await owner.GetAsync($"{Base}/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", sse.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await sse.Content.ReadAsStreamAsync(cts.Token));

        // The headers arrive once the subscription is registered: no event can be lost from here on.
        var foreignId = await CreateAsync(other);
        var ownId = await CreateAsync(owner);
        var dataLines = new List<string>();
        while (dataLines.Count < 1)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            Assert.NotNull(line);
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                dataLines.Add(line);
            }
        }

        using var payload = JsonDocument.Parse(dataLines[0]["data:".Length..]);
        Assert.Equal(ownId, payload.RootElement.GetProperty("accountId").GetString());
        Assert.Equal(AccountEventTypes.Created, payload.RootElement.GetProperty("type").GetString());
        Assert.NotEqual(foreignId, payload.RootElement.GetProperty("accountId").GetString());
        Assert.False(payload.RootElement.TryGetProperty("ownerId", out _));
    }

    [Fact]
    public async Task Events_AsAdmin_SeeEveryonesEvents()
    {
        var admin = factory.AdminClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var sse = await admin.GetAsync($"{Base}/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await sse.Content.ReadAsStreamAsync(cts.Token));

        var foreignId = await CreateAsync(factory.ClientFor("someone-else"));

        string? line;
        do
        {
            line = await reader.ReadLineAsync(cts.Token);
        }
        while (line is not null && !(line.StartsWith("data:", StringComparison.Ordinal) && line.Contains(foreignId, StringComparison.Ordinal)));
        Assert.NotNull(line);
    }
}

/// <summary>Feature flags (Microsoft.FeatureManagement): a disabled capability answers 404.</summary>
public sealed class FeatureFlagsDisabledFactory : AccountsApiFactory
{
    protected override Dictionary<string, string?> Settings
    {
        get
        {
            var settings = base.Settings;
            settings["FeatureManagement:AccountEventStream"] = "false";
            settings["FeatureManagement:CreditScoreLookup"] = "false";
            return settings;
        }
    }
}

public sealed class FeatureFlagTests(FeatureFlagsDisabledFactory factory) : IClassFixture<FeatureFlagsDisabledFactory>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/api/v1/accounts/events")]
    [InlineData("/api/v1/accounts/acc-1/credit-score")]
    public async Task DisabledFeature_Returns404(string path) =>
        Assert.Equal(HttpStatusCode.NotFound, (await factory.OwnerClient().GetAsync(path, _ct)).StatusCode);

    [Fact]
    public async Task OtherEndpoints_KeepWorking() =>
        Assert.Equal(HttpStatusCode.OK, (await factory.OwnerClient().GetAsync("/api/v1/accounts?limit=1", _ct)).StatusCode);
}
