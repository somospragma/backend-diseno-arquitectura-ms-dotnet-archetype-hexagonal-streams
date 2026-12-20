using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>PostgreSQL settings. The connection string itself comes from <c>ConnectionStrings:Accounts</c> (Key Vault in Azure).</summary>
public sealed class PersistenceOptions
{
    public const string Section = "Persistence";

    [Required(AllowEmptyStrings = false)]
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Npgsql pool upper bound per instance. Size it with the server connection limit divided by the instance count.</summary>
    [Range(1, 500)]
    public int MaxPoolSize { get; set; } = 50;

    [Range(0, 500)]
    public int MinPoolSize { get; set; } = 5;

    [Range(1, 3600)]
    public int ConnectionIdleLifetimeSeconds { get; set; } = 300;

    [Range(1, 300)]
    public int CommandTimeoutSeconds { get; set; } = 30;

    [Range(1, 300)]
    public int ConnectionTimeoutSeconds { get; set; } = 15;

    [Range(0, 10)]
    public int MaxRetryCount { get; set; } = 3;

    /// <summary>Applies pending EF migrations at startup. Intended for local development only: use a migration bundle elsewhere.</summary>
    public bool AutoMigrate { get; set; }
}

public static class PersistenceServiceCollectionExtensions
{
    /// <summary>
    /// Registers PostgreSQL (EF Core + Npgsql, pooled DbContext) as the implementation of the persistence ports.
    /// With <paramref name="enableOutbox"/> the durable IEventPublisher writes to the transactional outbox table.
    /// </summary>
    public static IServiceCollection AddPostgresPersistence(this IServiceCollection services, bool enableOutbox)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<PersistenceOptions>()
            .BindConfiguration(PersistenceOptions.Section)
            .Configure<IConfiguration>(
                (options, configuration) => options.ConnectionString = configuration.GetConnectionString("Accounts") ?? string.Empty)
            .ValidateDataAnnotations()
            .Validate(o => o.MinPoolSize <= o.MaxPoolSize, "Persistence:MinPoolSize must not exceed MaxPoolSize")
            .ValidateOnStart();

        services.AddDbContextPool<AccountsDbContext>((provider, builder) =>
        {
            var options = provider.GetRequiredService<IOptions<PersistenceOptions>>().Value;
            builder.UseNpgsql(
                    BuildConnectionString(options),
                    npgsql => npgsql
                        .EnableRetryOnFailure(options.MaxRetryCount)
                        .CommandTimeout(options.CommandTimeoutSeconds))
                .UseSnakeCaseNamingConvention();
        });
        services.AddScoped<IAccountRepository, EfAccountRepository>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IIdempotencyStore, EfIdempotencyStore>();
        if (enableOutbox)
        {
            services.AddScoped<IEventPublisher, OutboxEventPublisher>();
            services.AddScoped<IOutboxStore, EfOutboxStore>();
        }

        services.AddHealthChecks().AddDbContextCheck<AccountsDbContext>("postgres", tags: ["ready"]);
        return services;
    }

    /// <summary>Applies the pending EF Core migrations. Development convenience; production uses the migration bundle.</summary>
    public static async Task ApplyPersistenceMigrationsAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        var scope = services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static string BuildConnectionString(PersistenceOptions options)
    {
        var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString)
        {
            MaxPoolSize = options.MaxPoolSize,
            MinPoolSize = options.MinPoolSize,
            ConnectionIdleLifetime = options.ConnectionIdleLifetimeSeconds,
            Timeout = options.ConnectionTimeoutSeconds,
            CommandTimeout = options.CommandTimeoutSeconds,
        };
        return builder.ConnectionString;
    }
}
