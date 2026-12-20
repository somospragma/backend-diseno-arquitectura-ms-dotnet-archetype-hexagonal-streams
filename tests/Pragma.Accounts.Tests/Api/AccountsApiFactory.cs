using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Messaging;
using Pragma.Accounts.Infrastructure.Persistence;
using Pragma.Accounts.Tests.Support;

namespace Pragma.Accounts.Tests.Api;

/// <summary>Authenticates from test headers: X-Test-User is the object id, X-Test-Roles a comma separated list of App Roles.</summary>
internal sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string UserHeader = "X-Test-User";
    public const string RolesHeader = "X-Test-Roles";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(UserHeader, out var user) || string.IsNullOrWhiteSpace(user))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim> { new("oid", user.ToString()) };
        if (Request.Headers.TryGetValue(RolesHeader, out var roles))
        {
            claims.AddRange(roles.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(role => new Claim("roles", role.Trim())));
        }

        var identity = new ClaimsIdentity(claims, SchemeName, "name", "roles");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

/// <summary>
/// Starts the real application. The database is a SQLite file (WAL) with the same EF model as PostgreSQL, so the
/// outbox, idempotency and soft delete run for real; only authentication and the external provider are replaced.
/// </summary>
public class AccountsApiFactory : WebApplicationFactory<Program>
{
    public const string Owner = "owner-1";
    public const string OtherUser = "owner-2";
    public const string AdminUser = "admin-1";

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"accounts-test-{Guid.NewGuid():N}.db");

    public ICreditScoreGateway CreditScores { get; } = Substitute.For<ICreditScoreGateway>();

    public HealthStatus ReadinessStatus { get; set; } = HealthStatus.Healthy;

    protected virtual Dictionary<string, string?> Settings => new()
    {
        ["ConnectionStrings:Accounts"] = "Host=localhost;Database=accounts_test",
        ["AzureAd:TenantId"] = "11111111-1111-1111-1111-111111111111",
        ["AzureAd:ClientId"] = "22222222-2222-2222-2222-222222222222",
        ["CreditScore:BaseUrl"] = "http://credit-score.test",
        ["OpenApi:Enabled"] = "true",
        ["Cors:AllowedOrigins:0"] = "https://app.example.test",
        ["RateLimiting:PermitLimit"] = "100000",
    };

    protected virtual bool UseTestAuthentication => true;

    public HttpClient ClientFor(string user, params string[] roles)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, user);
        if (roles.Length > 0)
        {
            client.DefaultRequestHeaders.Add(TestAuthHandler.RolesHeader, string.Join(',', roles));
        }

        return client;
    }

    public HttpClient OwnerClient() => ClientFor(Owner);

    public HttpClient AdminClient() => ClientFor(AdminUser, "Accounts.Admin");

    internal async Task<TResult> WithDbAsync<TResult>(Func<AccountsDbContext, Task<TResult>> work)
    {
        var scope = Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await work(scope.ServiceProvider.GetRequiredService<AccountsDbContext>());
        }
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        return host;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Testing");
        foreach (var setting in Settings)
        {
            builder.UseSetting(setting.Key, setting.Value);
        }

        builder.ConfigureTestServices(services =>
        {
            ReplaceDatabase(services);
            services.RemoveAll<ICreditScoreGateway>();
            services.AddSingleton(CreditScores);
            services.Configure<HealthCheckServiceOptions>(options =>
            {
                options.Registrations.Clear();
                options.Registrations.Add(new HealthCheckRegistration("test", _ => new ToggleHealthCheck(this), null, ["ready"]));
            });
            if (UseTestAuthentication)
            {
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.PostConfigure<AuthenticationOptions>(options =>
                {
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                });
            }

            ConfigureServices(services);
        });
    }

    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { _databasePath, _databasePath + "-wal", _databasePath + "-shm" })
            {
                File.Delete(path);
            }
        }
    }

    private void ReplaceDatabase(IServiceCollection services)
    {
        var registrations = services.Where(d =>
            d.ServiceType == typeof(AccountsDbContext)
            || d.ServiceType == typeof(DbContextOptions)
            || (d.ServiceType.IsGenericType && d.ServiceType.GenericTypeArguments.Contains(typeof(AccountsDbContext)))).ToList();
        foreach (var registration in registrations)
        {
            services.Remove(registration);
        }

        services.AddDbContext<AccountsDbContext>(options =>
            options.UseSqlite($"Data Source={_databasePath};Pooling=False")
                .UseSnakeCaseNamingConvention()
                .ReplaceService<IModelCustomizer, SqliteModelCustomizer>());
    }

    private sealed class ToggleHealthCheck(AccountsApiFactory factory) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HealthCheckResult(factory.ReadinessStatus));
    }
}

/// <summary>The same application with the transactional outbox enabled and a recording broker instead of Azure Service Bus.</summary>
public sealed class OutboxApiFactory : AccountsApiFactory
{
    public RecordingDispatcher Broker { get; } = new();

    protected override Dictionary<string, string?> Settings
    {
        get
        {
            var settings = base.Settings;
            settings["Messaging:ServiceBus:ConnectionString"] = "Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=ZmFrZQ==";
            settings["Messaging:ServiceBus:QueueName"] = "accounts-events";
            settings["Messaging:ServiceBus:PollInterval"] = "00:00:00.050";
            settings["Messaging:ServiceBus:BatchSize"] = "10";
            return settings;
        }
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.RemoveAll<IOutboxDispatcher>();
        services.AddSingleton<IOutboxDispatcher>(Broker);
    }

    public sealed class RecordingDispatcher : IOutboxDispatcher
    {
        private readonly List<OutboxMessage> _messages = [];

        /// <summary>When set, every delivery fails with this exception (broker outage).</summary>
        public Exception? Failure { get; set; }

        public IReadOnlyList<OutboxMessage> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        public Task SendAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
        {
            if (Failure is { } failure)
            {
                return Task.FromException(failure);
            }

            lock (_messages)
            {
                _messages.AddRange(messages);
            }

            return Task.CompletedTask;
        }
    }
}

internal static class HttpClientExtensions
{
    public static HttpRequestMessage WithHeader(this HttpRequestMessage request, string name, string value)
    {
        request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    public static HttpRequestMessage WithIfMatch(this HttpRequestMessage request, string etag)
    {
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        return request;
    }
}
