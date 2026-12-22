using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Api.Bian;
using Pragma.Accounts.Tests.Support;
namespace Pragma.Accounts.Tests.Profiles.Bian;
/// <summary>The BIAN handlers with the real use cases over substituted ports.</summary>
public sealed class BianEndpointTests
{
    private readonly IAccountRepository _accounts = Substitute.For<IAccountRepository>();
    private readonly ICacheGateway _cache = Substitute.For<ICacheGateway>();
    private readonly IEventPublisher _events = Substitute.For<IEventPublisher>();
    private readonly IEventBroadcaster _broadcaster = Substitute.For<IEventBroadcaster>();
    private readonly PassThroughUnitOfWork _unitOfWork = new();
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly ClaimsPrincipal _user = new(new ClaimsIdentity([new Claim("oid", "owner-1")], "test"));
    public BianEndpointTests()
    {
        _accounts.AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>())
            .Returns(call => new Versioned<Account>(call.Arg<Account>(), new Revision("1")));
        _accounts.UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>())
            .Returns(call => new Versioned<Account>(call.Arg<Account>(), call.Arg<Revision>()));
    }
    private GetAccountUseCase Reader() => new(_accounts, _cache);
    private PatchAccountUseCase Patcher() => new(_accounts, _unitOfWork, _events, _broadcaster, _cache, _clock);
    private static InitiateCurrentAccountFacility InitiateBody() => new()
    {
        CurrentAccountNumber = new AccountIdentification { Name = "Ana Perez" },
        CustomerReference = new ItemInventory { ItemInventoryType = "ana.perez@example.com" },
        AccountType = new Currentaccounttypevalues { Value = "PersonalCurrentAccount" },
        AccountCurrency = "USD",
        AccountBalance = new Balance { AssetHolding = "10.50" },
    };
    [Fact]
    public async Task Initiate_OpensTheAccountAndReturnsTheBianView()
    {
        var useCase = new CreateAccountUseCase(_accounts, _unitOfWork, _events, _broadcaster, _cache, _clock);
        var result = await BianCurrentAccountEndpoints.InitiateAsync(InitiateBody(), _user, useCase, _ct);
        Assert.Equal("Ana Perez", result.Value!.CurrentAccountNumber!.Name);
        Assert.Equal("PersonalCurrentAccount", result.Value.AccountType!.Value);
        Assert.Equal("10.50", result.Value.AccountBalance!.AssetHolding);
        Assert.Equal("Enabled", result.Value.AccountStatus!.Value);
        await _accounts.Received(1).AddAsync(
            Arg.Is<Account>(a => a.AccountType.Value == "PERSONAL" && a.OwnerId == "owner-1" && a.Balance.Amount == 10.50m),
            _ct);
    }
    [Fact]
    public async Task Retrieve_ReturnsTheBianView_AndMapsUnknownDomainTypesToStandard()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), _ct).Returns(TestData.Stored());
        var result = await BianCurrentAccountEndpoints.RetrieveAsync("acc-1", _user, Reader(), _ct);
        Assert.Equal("acc-1", result.Value!.CurrentAccountNumber!.Account);
        Assert.Equal("StandardCurrentAccount", result.Value.AccountType!.Value);
        Assert.Equal("100", result.Value.AccountBalance!.AssetHolding);
        Assert.Equal("USD", result.Value.AccountCurrency);
    }
    [Fact]
    public async Task Retrieve_MalformedId_LooksLikeAMissingAccount() =>
        await Assert.ThrowsAsync<AccountNotFoundException>(() => BianCurrentAccountEndpoints.RetrieveAsync("bad id", _user, Reader(), _ct));
    [Fact]
    public async Task Update_WithoutIfMatch_ReadsTheCurrentVersionFirst()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), _ct).Returns(TestData.Stored(revision: "4"));
        var http = new DefaultHttpContext();
        var body = new UpdateCurrentAccountFacility { AccountStatus = new Accountstatustypevalues { Value = "Disabled" } };
        var result = await BianCurrentAccountEndpoints.UpdateAsync("acc-1", body, http, _user, Reader(), Patcher(), _ct);
        Assert.Equal("Disabled", result.Value!.AccountStatus!.Value);
        Assert.Equal("\"4\"", http.Response.Headers.ETag.ToString());
    }
    [Fact]
    public async Task Update_WithAStaleIfMatch_IsAConcurrencyConflict()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), _ct).Returns(TestData.Stored(revision: "4"));
        var http = new DefaultHttpContext();
        http.Request.Headers["If-Match"] = "\"5\"";
        var body = new UpdateCurrentAccountFacility { CurrentAccountNumber = new AccountIdentification { Name = "Luis Gomez" } };
        await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => BianCurrentAccountEndpoints.UpdateAsync("acc-1", body, http, _user, Reader(), Patcher(), _ct));
    }
    [Fact]
    public async Task Control_ChangesTheStatus()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), _ct).Returns(TestData.Stored(revision: "2"));
        var body = new ControlCurrentAccountFacility { AccountStatus = new Accountstatustypevalues { Value = "Pending" } };
        var result = await BianCurrentAccountEndpoints.ControlAsync("acc-1", body, new DefaultHttpContext(), _user, Reader(), Patcher(), _ct);
        Assert.Equal("Pending", result.Value!.AccountStatus!.Value);
        await _events.Received(1).PublishAsync(Arg.Is<AccountEvent>(e => e.Type == "ACCOUNT_UPDATED"), _ct);
    }
}
