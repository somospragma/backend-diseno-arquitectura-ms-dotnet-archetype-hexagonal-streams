using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Cache;
using Pragma.Accounts.Infrastructure.CreditScore;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Tests.Infrastructure;

public sealed class DistributedAccountCacheTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static DistributedAccountCache Create(IDistributedCache cache) =>
        new(cache, Options.Create(new CacheOptions()), NullLogger<DistributedAccountCache>.Instance);

    [Fact]
    public async Task SetThenGet_RoundTripsTheAggregate_AndEvictRemoves()
    {
        var cache = Create(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var account = TestData.Stored(revision: "7");

        await cache.SetAsync(account, _ct);
        var hit = await cache.GetAsync(account.Value.Id, _ct);
        await cache.EvictAsync(account.Value.Id, _ct);

        Assert.NotNull(hit);
        Assert.Equal("ana.perez@example.com", hit.Value.Email.Value);
        Assert.Equal("owner-1", hit.Value.OwnerId);
        Assert.Equal("7", hit.Revision.Value);
        Assert.Equal(AccountStatus.Active, hit.Value.Status);
        Assert.Null(await cache.GetAsync(account.Value.Id, _ct));
    }

    [Fact]
    public async Task Failures_AreSwallowed()
    {
        var broken = Substitute.For<IDistributedCache>();
        broken.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("down"));
        broken.SetAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("down"));
        broken.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("down"));
        var cache = Create(broken);

        Assert.Null(await cache.GetAsync(AccountId.Parse("acc-1"), _ct));
        await cache.SetAsync(TestData.Stored(), _ct);
        await cache.EvictAsync(AccountId.Parse("acc-1"), _ct);
    }

    [Fact]
    public async Task Get_AnEntryWithoutRevision_WrittenByAnOlderRelease_IsAMiss()
    {
        var store = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        const string oldEntry = """{"id":"acc-1","holderName":"Ana Perez","email":"ana.perez@example.com","accountType":"SAVINGS","balance":100,"status":"ACTIVE","ownerId":"owner-1","createdAt":"2026-01-15T10:00:00+00:00","version":3}""";
        await store.SetAsync(DistributedAccountCache.Key("acc-1"), Encoding.UTF8.GetBytes(oldEntry), _ct);

        Assert.Null(await Create(store).GetAsync(AccountId.Parse("acc-1"), _ct));
    }

    [Fact]
    public async Task CorruptEntry_IsTreatedAsAMiss()
    {
        var store = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        await store.SetAsync(DistributedAccountCache.Key("acc-1"), Encoding.UTF8.GetBytes("""{"id":"acc-1","status":"WEIRD"}"""), _ct);

        Assert.Null(await Create(store).GetAsync(AccountId.Parse("acc-1"), _ct));
    }

    [Fact]
    public void Key_IsNamespaced() => Assert.Equal("accounts:acc-1", DistributedAccountCache.Key("acc-1"));

    [Fact]
    public async Task HealthCheck_IsHealthyWhenRedisAnswers_AndDegradedWhenItDoesNot()
    {
        var healthy = new RedisHealthCheck(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var broken = Substitute.For<IDistributedCache>();
        broken.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("no redis"));

        Assert.Equal(HealthStatus.Healthy, (await healthy.CheckHealthAsync(new HealthCheckContext(), _ct)).Status);
        Assert.Equal(HealthStatus.Degraded, (await new RedisHealthCheck(broken).CheckHealthAsync(new HealthCheckContext(), _ct)).Status);
    }

    [Fact]
    public void Registration_AppliesRedisTimeouts_AndValidatesOptions()
    {
        var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Redis"] = "localhost:6379",
                ["Cache:ConnectTimeoutMilliseconds"] = "1500",
                ["Cache:SyncTimeoutMilliseconds"] = "700",
                ["Cache:AsyncTimeoutMilliseconds"] = "800",
            }).Build())
            .AddRedisAccountCache()
            .BuildServiceProvider();

        var redis = provider.GetRequiredService<IOptions<Microsoft.Extensions.Caching.StackExchangeRedis.RedisCacheOptions>>().Value;

        Assert.Equal(1500, redis.ConfigurationOptions!.ConnectTimeout);
        Assert.Equal(700, redis.ConfigurationOptions.SyncTimeout);
        Assert.Equal(800, redis.ConfigurationOptions.AsyncTimeout);
        Assert.False(redis.ConfigurationOptions.AbortOnConnectFail);
        Assert.IsType<DistributedAccountCache>(provider.GetRequiredService<ICacheGateway>());
    }

    [Theory]
    [InlineData("", "00:05:00")]
    [InlineData("localhost:6379", "00:00:00")]
    public void Registration_RejectsMissingConnectionOrNonPositiveTtl(string connection, string ttl)
    {
        var provider = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Redis"] = connection,
                ["Cache:Ttl"] = ttl,
            }).Build())
            .AddRedisAccountCache()
            .BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<CacheOptions>>().Value);
    }
}

public sealed class HttpCreditScoreGatewayTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static HttpCreditScoreGateway Create(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(new HttpClient(new StubHandler(responder)) { BaseAddress = new Uri("http://provider") });

    [Fact]
    public async Task Get_MapsProviderResponse()
    {
        var gateway = Create(request =>
        {
            Assert.Equal("/api/v1/credit-scores/acc%201", request.RequestUri!.AbsolutePath);
            return Json("""{"accountId":"acc 1","score":710,"rating":"A"}""");
        });

        var score = await gateway.GetAsync("acc 1", _ct);

        Assert.Equal(new CreditScore("acc 1", 710, "A"), score);
    }

    [Fact]
    public async Task Get_MissingRating_DefaultsToUnknown()
    {
        var score = await Create(_ => Json("""{"score":500}""")).GetAsync("acc-1", _ct);

        Assert.Equal("UNKNOWN", score.Rating);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Get_ProviderError_ThrowsTechnical(HttpStatusCode status)
    {
        var ex = await Assert.ThrowsAsync<TechnicalException>(() => Create(_ => new HttpResponseMessage(status)).GetAsync("acc-1", _ct));

        Assert.Equal(ErrorCatalog.CreditScoreUnavailable, ex.Error);
    }

    [Fact]
    public async Task Get_NullBody_ThrowsTechnical() =>
        await Assert.ThrowsAsync<TechnicalException>(() => Create(_ => Json("null")).GetAsync("acc-1", _ct));

    [Fact]
    public async Task Get_MalformedBody_ThrowsTechnical() =>
        await Assert.ThrowsAsync<TechnicalException>(() => Create(_ => Json("{not json")).GetAsync("acc-1", _ct));

    [Fact]
    public async Task Get_Timeout_ThrowsTechnical() =>
        await Assert.ThrowsAsync<TechnicalException>(() =>
            Create(_ => throw new TaskCanceledException("timeout")).GetAsync("acc-1", _ct));

    [Fact]
    public async Task Get_CallerCancellation_IsNotWrapped()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Create(_ => throw new TaskCanceledException("cancelled")).GetAsync("acc-1", cts.Token));
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}

/// <summary>The resilience pipeline of the credit score client: configured explicitly, verified by behavior.</summary>
public sealed class CreditScoreResilienceTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static ServiceProvider Build(Dictionary<string, string?> overrides, Func<HttpRequestMessage, Task<HttpResponseMessage>> primary)
    {
        var settings = new Dictionary<string, string?>
        {
            ["CreditScore:BaseUrl"] = "http://provider",
            ["CreditScore:RetryDelay"] = "00:00:00.001",
            ["CreditScore:AttemptTimeout"] = "00:00:01",
            ["CreditScore:TotalTimeout"] = "00:00:05",
            ["CreditScore:CircuitBreakSamplingDuration"] = "00:00:02",
        };
        foreach (var pair in overrides)
        {
            settings[pair.Key] = pair.Value;
        }

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddHttpCreditScoreGateway().ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler(primary));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Pipeline_UsesExponentialBackoffWithJitter_AndTheConfiguredBudgets()
    {
        using var provider = Build(new() { ["CreditScore:MaxRetryAttempts"] = "2", ["CreditScore:MaxConcurrentRequests"] = "3" }, _ => Task.FromResult(new HttpResponseMessage()));

        var options = provider.GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>().Get("ICreditScoreGateway-standard");

        Assert.Equal(Polly.DelayBackoffType.Exponential, options.Retry.BackoffType);
        Assert.True(options.Retry.UseJitter);
        Assert.Equal(2, options.Retry.MaxRetryAttempts);
        Assert.Equal(TimeSpan.FromSeconds(1), options.AttemptTimeout.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(5), options.TotalRequestTimeout.Timeout);
        Assert.Equal(3, options.RateLimiter.DefaultRateLimiterOptions.PermitLimit);
        Assert.Equal(0, options.RateLimiter.DefaultRateLimiterOptions.QueueLimit);
    }

    [Fact]
    public async Task TransientFailures_AreRetried_ThenSucceed()
    {
        var calls = 0;
        using var provider = Build(new() { ["CreditScore:MaxRetryAttempts"] = "3" }, _ =>
            Task.FromResult(Interlocked.Increment(ref calls) < 3
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"score":700,"rating":"B"}""", Encoding.UTF8, "application/json") }));

        var score = await provider.GetRequiredService<ICreditScoreGateway>().GetAsync("acc-1", _ct);

        Assert.Equal(700, score.Score);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task PersistentFailures_StopAfterTheRetryBudget_AndSurfaceAsTechnicalError()
    {
        var calls = 0;
        using var provider = Build(new() { ["CreditScore:MaxRetryAttempts"] = "2" }, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        await Assert.ThrowsAsync<TechnicalException>(() => provider.GetRequiredService<ICreditScoreGateway>().GetAsync("acc-1", _ct));

        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task SlowProvider_IsCutByTheAttemptTimeout_WithinTheTotalBudget()
    {
        using var provider = Build(
            new() { ["CreditScore:MaxRetryAttempts"] = "1", ["CreditScore:AttemptTimeout"] = "00:00:00.100", ["CreditScore:TotalTimeout"] = "00:00:01" },
            async _ =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        var started = TimeProvider.System.GetTimestamp();

        await Assert.ThrowsAsync<TechnicalException>(() => provider.GetRequiredService<ICreditScoreGateway>().GetAsync("acc-1", _ct));

        Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Bulkhead_RejectsCallsBeyondTheConcurrencyLimit_WithoutQueueing()
    {
        var release = new TaskCompletionSource();
        using var provider = Build(new() { ["CreditScore:MaxConcurrentRequests"] = "1", ["CreditScore:MaxRetryAttempts"] = "1" }, async _ =>
        {
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"score":1}""", Encoding.UTF8, "application/json") };
        });
        var gateway = provider.GetRequiredService<ICreditScoreGateway>();

        var first = gateway.GetAsync("acc-1", _ct);
        await Task.Delay(100, _ct);
        var second = await Assert.ThrowsAsync<TechnicalException>(() => gateway.GetAsync("acc-2", _ct));
        release.SetResult();

        Assert.Equal(ErrorCatalog.CreditScoreUnavailable, second.Error);
        Assert.Equal(1, (await first).Score);
    }

    [Theory]
    [InlineData("CreditScore:BaseUrl", null)]
    [InlineData("CreditScore:TotalTimeout", "00:00:01")]
    [InlineData("CreditScore:CircuitBreakSamplingDuration", "00:00:01")]
    [InlineData("CreditScore:MaxConcurrentRequests", "0")]
    public void Options_AreValidatedOnStart(string key, string? value)
    {
        using var provider = Build(new() { [key] = value }, _ => Task.FromResult(new HttpResponseMessage()));

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<CreditScoreOptions>>().Value);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        // WaitAsync makes the fake honor cancellation like a real socket would.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request).WaitAsync(cancellationToken);
    }
}

public sealed class DataMaskerTests
{
    [Theory]
    [InlineData("ana.perez@example.com", "a***@example.com")]
    [InlineData("noatsign", "****")]
    [InlineData("@example.com", "****")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void MaskEmail(string? input, string expected) => Assert.Equal(expected, DataMasker.MaskEmail(input));

    [Theory]
    [InlineData("1234567890", "****7890")]
    [InlineData("123", "****")]
    [InlineData("", "")]
    public void MaskLastFour(string input, string expected) => Assert.Equal(expected, DataMasker.MaskLastFour(input));
}
