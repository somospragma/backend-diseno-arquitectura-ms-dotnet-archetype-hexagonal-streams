using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pragma.Accounts.Application;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Persistence;

namespace Pragma.Accounts.Tests.Application;

/// <summary>Composition root: Key Vault is opt-in, optional adapters are registered only when configured, exporters follow configuration.</summary>
public sealed class ApplicationCompositionTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    [Fact]
    public void KeyVault_IsNotAdded_WithoutAnUri()
    {
        var builder = new ConfigurationBuilder();

        builder.AddAccountsKeyVault(Config(("KeyVault:Uri", null)));

        Assert.Empty(builder.Sources);
    }

    [Fact]
    public void KeyVault_IsAdded_WhenTheUriIsConfigured()
    {
        var builder = new ConfigurationBuilder();

        // Adding the source does not connect: the vault is only read when the configuration is built.
        builder.AddAccountsKeyVault(Config(("KeyVault:Uri", "https://kv-accounts-test.vault.azure.net/"), ("KeyVault:ReloadIntervalMinutes", "10")));

        Assert.Single(builder.Sources);
    }

    [Fact]
    public void Adapters_WithoutOptionalConfiguration_UseThePortsThatDoNothing()
    {
        var configuration = Config(("ConnectionStrings:Accounts", "Host=localhost;Database=x"));
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSingleton<IConfiguration>(configuration);

        services.AddAccountsAdapters(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.Equal("NoOpEventPublisher", scope.ServiceProvider.GetRequiredService<IEventPublisher>().GetType().Name);
        Assert.Equal("NoCacheGateway", provider.GetRequiredService<ICacheGateway>().GetType().Name);
        Assert.Null(scope.ServiceProvider.GetService<IOutboxStore>());
    }

    [Fact]
    public async Task NoCacheGateway_AlwaysMisses_AndNoOpPublisher_AcceptsEverything()
    {
        var configuration = Config(("ConnectionStrings:Accounts", "Host=localhost;Database=x"));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddAccountsAdapters(configuration);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var cache = provider.GetRequiredService<ICacheGateway>();
        var id = AccountId.Parse("acc-1");

        await cache.SetAsync(TestData.Account(), TestContext.Current.CancellationToken);
        await cache.EvictAsync(id, TestContext.Current.CancellationToken);
        await scope.ServiceProvider.GetRequiredService<IEventPublisher>()
            .PublishAsync(new AccountEvent("acc-1", "evt-1", AccountEventTypes.Created, TestData.Now, "owner-1"), TestContext.Current.CancellationToken);

        Assert.Null(await cache.GetAsync(id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Adapters_WithRedisAndServiceBusConfiguration_RegisterThem()
    {
        var configuration = Config(
            ("ConnectionStrings:Accounts", "Host=localhost;Database=x"),
            ("ConnectionStrings:Redis", "localhost:6379"),
            ("Messaging:ServiceBus:QueueName", "accounts-events"),
            ("Messaging:ServiceBus:ConnectionString", "Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=ZmFrZQ=="));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddAccountsAdapters(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.Equal("DistributedAccountCache", provider.GetRequiredService<ICacheGateway>().GetType().Name);
        Assert.Equal("OutboxEventPublisher", scope.ServiceProvider.GetRequiredService<IEventPublisher>().GetType().Name);
        Assert.NotNull(scope.ServiceProvider.GetService<IOutboxStore>());
    }

    [Fact]
    public void Observability_ActivatesTheExportersOnlyWhenTheirSettingExists()
    {
        var plain = new ServiceCollection();
        plain.AddAccountsObservability(Config());

        var exporting = new ServiceCollection();
        exporting.AddAccountsObservability(Config(
            ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://collector:4317"),
            ("APPLICATIONINSIGHTS_CONNECTION_STRING", "InstrumentationKey=00000000-0000-0000-0000-000000000000")));

        Assert.True(exporting.Count > plain.Count);
    }

    [Fact]
    public void UseCases_AreRegistered_ForEveryOperation()
    {
        var services = new ServiceCollection();

        services.AddAccountsUseCases();

        Assert.Contains(services, d => d.ServiceType == typeof(CreateAccountUseCase));
        Assert.Contains(services, d => d.ServiceType == typeof(StreamAccountEventsUseCase));
        Assert.Contains(services, d => d.ServiceType == typeof(TimeProvider));
    }

    [Fact]
    public void DesignTimeFactory_BuildsAContextWithoutConnecting()
    {
        var factory = (IDesignTimeDbContextFactory<AccountsDbContext>)Activator.CreateInstance(
            typeof(AccountsDbContext).Assembly.GetType("Pragma.Accounts.Infrastructure.Persistence.AccountsDbContextFactory")!)!;

        using var context = factory.CreateDbContext([]);

        Assert.True(context.Database.IsNpgsql());
        Assert.NotEmpty(context.Database.GetMigrations());
    }
}
