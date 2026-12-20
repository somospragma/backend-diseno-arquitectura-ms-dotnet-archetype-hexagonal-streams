using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Infrastructure.Api;
using Pragma.Accounts.Infrastructure.Persistence;

namespace Pragma.Accounts.Tests.Api;

public sealed class IdempotencyApiTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private const string Base = AccountEndpoints.BasePath;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AccountRequest NewAccount(string holder = "Ana Perez") => new(holder, "ana.perez@example.com", "SAVINGS", 100m);

    private Task<HttpResponseMessage> PostAsync(HttpClient client, AccountRequest body, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Base) { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return client.SendAsync(request, _ct);
    }

    [Fact]
    public async Task ReplayingTheSameRequest_ReturnsTheStoredResponse_AndCreatesOneAccount()
    {
        var client = factory.ClientFor("idem-1");
        var key = $"key-{Guid.NewGuid():N}";

        var first = await PostAsync(client, NewAccount(), key);
        var second = await PostAsync(client, NewAccount(), key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        var firstBody = await first.Content.ReadFromJsonAsync<AccountResponse>(_ct);
        var secondBody = await second.Content.ReadFromJsonAsync<AccountResponse>(_ct);
        Assert.Equal(firstBody!.Id, secondBody!.Id);
        var page = await client.GetFromJsonAsync<AccountPage>($"{Base}?limit=100", _ct);
        Assert.Single(page!.Items);
    }

    [Fact]
    public async Task ConcurrentRetries_CreateExactlyOneAccount()
    {
        var client = factory.ClientFor("idem-2");
        var key = $"race-{Guid.NewGuid():N}";

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PostAsync(client, NewAccount(), key)));

        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created && !r.Headers.Contains("Idempotent-Replayed")));
        Assert.Single((await client.GetFromJsonAsync<AccountPage>($"{Base}?limit=100", _ct))!.Items);
    }

    [Fact]
    public async Task SameKeyWithADifferentBody_Returns422()
    {
        var client = factory.ClientFor("idem-3");
        var key = $"key-{Guid.NewGuid():N}";
        await PostAsync(client, NewAccount(), key);

        var response = await PostAsync(client, NewAccount("Otra Persona"), key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_ct));
        Assert.Equal(ErrorCatalog.IdempotencyKeyReused.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheSameKeyFromAnotherUser_IsAnIndependentRequest()
    {
        var key = $"key-{Guid.NewGuid():N}";

        var first = await PostAsync(factory.ClientFor("idem-4a"), NewAccount(), key);
        var second = await PostAsync(factory.ClientFor("idem-4b"), NewAccount(), key);

        Assert.False(second.Headers.Contains("Idempotent-Replayed"));
        Assert.NotEqual(first.Headers.Location, second.Headers.Location);
    }

    [Fact]
    public async Task WithoutTheHeader_EveryPostCreatesAnAccount()
    {
        var client = factory.ClientFor("idem-5");

        await PostAsync(client, NewAccount(), null);
        await PostAsync(client, NewAccount(), null);

        Assert.Equal(2, (await client.GetFromJsonAsync<AccountPage>($"{Base}?limit=100", _ct))!.Items.Count);
    }

    [Fact]
    public async Task AFailedValidation_DoesNotConsumeTheKey()
    {
        var client = factory.ClientFor("idem-6");
        var key = $"key-{Guid.NewGuid():N}";

        var invalid = await PostAsync(client, new AccountRequest("", "x", "y", -1m), key);
        var corrected = await PostAsync(client, NewAccount(), key);

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.Created, corrected.StatusCode);
        Assert.False(corrected.Headers.Contains("Idempotent-Replayed"));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has spaces in it")]
    [InlineData("semi;colon-key-1")]
    public async Task InvalidKeyFormat_Returns400(string key)
    {
        var response = await PostAsync(factory.OwnerClient(), NewAccount(), key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TheStoredKey_IsPersistedInTheDatabase()
    {
        var key = $"key-{Guid.NewGuid():N}";
        await PostAsync(factory.ClientFor("idem-7"), NewAccount(), key);

        var row = await factory.WithDbAsync(db => db.IdempotencyKeys.AsNoTracking().SingleAsync(k => k.Key == key, _ct));

        Assert.Equal("idem-7", row.OwnerId);
        Assert.Equal(201, row.ResponseStatusCode);
        Assert.Equal("Completed", row.State.ToString());
    }
}

/// <summary>Transactional outbox end to end: API write, relay (bounded Channel) and the broker, against a real EF model.</summary>
public sealed class OutboxApiTests(OutboxApiFactory factory) : IClassFixture<OutboxApiFactory>
{
    private const string Base = AccountEndpoints.BasePath;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private async Task<string> CreateAsync(string holder = "Ana Perez")
    {
        var response = await factory.OwnerClient().PostAsJsonAsync(Base, new AccountRequest(holder, "ana.perez@example.com", "SAVINGS", 10m), _ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountResponse>(_ct))!.Id;
    }

    private async Task<OutboxMessage> WaitForAsync(string accountId, string type)
    {
        for (var i = 0; i < 200; i++)
        {
            var message = factory.Broker.Messages.FirstOrDefault(m => m.Type == type && m.Payload.Contains(accountId, StringComparison.Ordinal));
            if (message is not null)
            {
                return message;
            }

            await Task.Delay(50, _ct);
        }

        throw new TimeoutException($"{type} for {accountId} was not delivered");
    }

    [Fact]
    public async Task CreatedAccount_IsDeliveredToTheBrokerWithAVersionedPayload()
    {
        var id = await CreateAsync();

        var message = await WaitForAsync(id, AccountEventTypes.Created);

        using var payload = JsonDocument.Parse(message.Payload);
        Assert.Equal(id, payload.RootElement.GetProperty("accountId").GetString());
        Assert.Equal(AccountEventTypes.Created, payload.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, payload.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(AccountsApiFactory.Owner, payload.RootElement.GetProperty("ownerId").GetString());
        Assert.Equal(message.Id, payload.RootElement.GetProperty("eventId").GetString());
    }

    [Fact]
    public async Task EveryMutation_PublishesItsOwnEvent_AndTheOutboxRowEndsDispatched()
    {
        var id = await CreateAsync();
        using var etagResponse = await factory.OwnerClient().GetAsync($"{Base}/{id}", _ct);
        using var update = new HttpRequestMessage(HttpMethod.Put, $"{Base}/{id}")
        {
            Content = JsonContent.Create(new AccountRequest("Luis Gomez", "luis@example.com", "CHECKING", 5m)),
        }.WithIfMatch(etagResponse.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await factory.OwnerClient().SendAsync(update, _ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await factory.AdminClient().DeleteAsync($"{Base}/{id}", _ct)).StatusCode);

        await WaitForAsync(id, AccountEventTypes.Created);
        await WaitForAsync(id, AccountEventTypes.Updated);
        await WaitForAsync(id, AccountEventTypes.Deleted);

        for (var i = 0; i < 100; i++)
        {
            var pending = await factory.WithDbAsync(db => db.Outbox.CountAsync(o => o.State == OutboxState.Pending && o.Payload.Contains(id), _ct));
            if (pending == 0)
            {
                break;
            }

            await Task.Delay(50, _ct);
        }

        var rows = await factory.WithDbAsync(db => db.Outbox.AsNoTracking().Where(o => o.Payload.Contains(id)).ToListAsync(_ct));
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal(OutboxState.Dispatched, row.State));
    }

    [Fact]
    public async Task ARejectedWrite_LeavesNoOrphanEvent()
    {
        var before = await factory.WithDbAsync(db => db.Outbox.CountAsync(_ct));

        var response = await factory.OwnerClient().PostAsJsonAsync(Base, new AccountRequest("", "x", "y", -1m), _ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await factory.WithDbAsync(db => db.Outbox.CountAsync(_ct)));
    }

    [Fact]
    public async Task WhileTheBrokerIsDown_EventsStayInTheOutbox_ThenAreDeliveredOnRecovery()
    {
        factory.Broker.Failure = new InvalidOperationException("Service Bus unavailable");
        var id = await CreateAsync("Broker Outage");

        // The API call succeeded and the event is durable even though delivery fails.
        await Task.Delay(400, _ct);
        Assert.DoesNotContain(factory.Broker.Messages, m => m.Payload.Contains(id, StringComparison.Ordinal));
        var stored = await factory.WithDbAsync(db => db.Outbox.AsNoTracking().Where(o => o.Payload.Contains(id)).SingleAsync(_ct));
        Assert.Equal(OutboxState.Pending, stored.State);

        factory.Broker.Failure = null;
        // Retries back off exponentially; make the pending row due now instead of waiting for the delay.
        await factory.WithDbAsync(db => db.Outbox.Where(o => o.Id == stored.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextAttemptAt, TestData.Now), _ct));

        var delivered = await WaitForAsync(id, AccountEventTypes.Created);
        Assert.Equal(stored.Id, delivered.Id);
    }
}
