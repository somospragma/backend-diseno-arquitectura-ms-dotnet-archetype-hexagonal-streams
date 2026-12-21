using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Tests.Support;

namespace Pragma.Accounts.Tests.Api;

public sealed class PlatformApiTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task HealthLive_Returns200_WithoutCheckingDependencies()
    {
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", _ct)).StatusCode);
    }

    [Theory]
    [InlineData(HealthStatus.Healthy, HttpStatusCode.OK)]
    [InlineData(HealthStatus.Degraded, HttpStatusCode.OK)]
    [InlineData(HealthStatus.Unhealthy, HttpStatusCode.ServiceUnavailable)]
    public async Task HealthReady_ReflectsTheStateOfTheDependencies(HealthStatus status, HttpStatusCode expected)
    {
        using var client = factory.CreateClient();
        factory.ReadinessStatus = status;
        try
        {
            Assert.Equal(expected, (await client.GetAsync("/health/ready", _ct)).StatusCode);
        }
        finally
        {
            factory.ReadinessStatus = HealthStatus.Healthy;
        }
    }

    [Fact]
    public async Task OpenApiDocument_MatchesTheCommittedContract()
    {
        using var client = factory.CreateClient();
        var generated = Normalize(await client.GetStringAsync("/openapi/v1.json", _ct));
        var contract = RepoPaths.Combine("docs", "openapi", "accounts.v1.json");
        if (Environment.GetEnvironmentVariable("UPDATE_CONTRACTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(contract)!);
            await File.WriteAllTextAsync(contract, generated, _ct);
        }

        Assert.True(File.Exists(contract), "docs/openapi/accounts.v1.json is missing. Run the tests with UPDATE_CONTRACTS=1 to generate it.");
        var committed = await File.ReadAllTextAsync(contract, _ct);
        Assert.True(
            committed == generated,
            "The API contract changed. If the change is intentional and compatible, regenerate with UPDATE_CONTRACTS=1 and review the diff (see docs/api-compatibility.md).");
    }

    [Fact]
    public async Task OpenApiDocument_IsVersion3_1_AndDescribesSecurityConcurrencyAndStreaming()
    {
        using var client = factory.CreateClient();
        var document = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json", _ct))!;

        Assert.StartsWith("3.1", document["openapi"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("bearer", document["components"]!["securitySchemes"]!["Bearer"]!["scheme"]!.GetValue<string>());
        var paths = document["paths"]!.AsObject();
        Assert.True(paths.ContainsKey("/api/v1/accounts"));
        Assert.True(paths.ContainsKey("/api/v1/accounts/{id}"));
        Assert.NotNull(paths["/api/v1/accounts/events"]!["get"]!["responses"]!["200"]!["content"]!["text/event-stream"]);
        var responses = paths["/api/v1/accounts/{id}"]!["put"]!["responses"]!.AsObject();
        Assert.True(responses.ContainsKey("412"));
        Assert.True(responses.ContainsKey("428"));
    }

    [Fact]
    public async Task SwaggerUi_IsServed_WhenEnabledByConfiguration()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/swagger/index.html", _ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Strict-Transport-Security", string.Join(',', response.Headers.Select(h => h.Key)), StringComparison.Ordinal);
        Assert.Contains("script-src", string.Join(' ', response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
    }

    private static string Normalize(string json) =>
        JsonSerializer.Serialize(JsonNode.Parse(json), new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
}

public sealed class DocsDisabledFactory : AccountsApiFactory
{
    protected override Dictionary<string, string?> Settings
    {
        get
        {
            var settings = base.Settings;
            settings["OpenApi:Enabled"] = "false";
            return settings;
        }
    }
}

public sealed class DocsDisabledTests(DocsDisabledFactory factory) : IClassFixture<DocsDisabledFactory>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/openapi/v1.json")]
    [InlineData("/swagger/index.html")]
    public async Task OpenApiAndSwagger_AreNotPublished(string path)
    {
        using var client = factory.OwnerClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path, _ct)).StatusCode);
    }
}

/// <summary>Configuration is validated when the host starts: a service without required settings must not come up.</summary>
public sealed class StartupWithoutConfigurationTests
{
    [Fact]
    public void WithoutRequiredSettings_TheHostFailsToStart_NamingTheMissingOptions()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validations = Flatten(failure).OfType<OptionsValidationException>().ToList();
        Assert.NotEmpty(validations);
        var all = string.Join(' ', validations.SelectMany(v => v.Failures));
        Assert.Contains("TenantId", all, StringComparison.Ordinal);
    }

    [Fact]
    public void WithOnlyTheIdentitySettingsMissing_TheHostStillFails()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Accounts", "Host=localhost;Database=x");
            builder.UseSetting("CreditScore:BaseUrl", "http://credit.test");
        });

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = Flatten(failure).OfType<OptionsValidationException>().First();
        Assert.Contains(validation.Failures, f => f.Contains("TenantId", StringComparison.Ordinal) || f.Contains("ClientId", StringComparison.Ordinal));
    }

    [Fact]
    public void WithAWildcardCorsOrigin_TheHostFailsToStart()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Accounts", "Host=localhost;Database=x");
            builder.UseSetting("CreditScore:BaseUrl", "http://credit.test");
            builder.UseSetting("AzureAd:TenantId", "11111111-1111-1111-1111-111111111111");
            builder.UseSetting("AzureAd:ClientId", "22222222-2222-2222-2222-222222222222");
            builder.UseSetting("Cors:AllowedOrigins:0", "*");
        });

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = Flatten(failure).OfType<OptionsValidationException>().First();
        Assert.Contains(validation.Failures, f => f.Contains("wildcards", StringComparison.Ordinal));
    }

    private static IEnumerable<Exception> Flatten(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            yield return current;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(Flatten))
                {
                    yield return inner;
                }
            }

            if (current.InnerException is null)
            {
                yield break;
            }
        }
    }
}
