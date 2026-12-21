using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Pragma.Accounts.Infrastructure.Persistence;

namespace Pragma.Accounts.Tests.Support;

/// <summary>SQLite in memory with the same EF model as PostgreSQL (and the same snake_case conventions).</summary>
internal sealed class TestDb : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public CommandCounter Commands { get; } = new();

    public static async Task<TestDb> CreateAsync(CancellationToken cancellationToken)
    {
        var db = new TestDb();
        await db._connection.OpenAsync(cancellationToken);
        await using var context = db.NewContext();
        await context.Database.EnsureCreatedAsync(cancellationToken);
        return db;
    }

    public AccountsDbContext NewContext() => new(Options(_connection, Commands));

    public static DbContextOptions<AccountsDbContext> Options(DbConnection connection, CommandCounter? counter = null)
    {
        var builder = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseSqlite(connection)
            .UseSnakeCaseNamingConvention()
            .ReplaceService<IModelCustomizer, SqliteModelCustomizer>();
        if (counter is not null)
        {
            builder.AddInterceptors(counter);
        }

        return builder.Options;
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}

/// <summary>
/// SQLite cannot compare DateTimeOffset values in SQL. After the production model is built, every DateTimeOffset column
/// is stored as a sortable binary value (test-only; PostgreSQL keeps timestamptz).
/// </summary>
#pragma warning disable EF1001 // ModelCustomizer is the documented extension point for this workaround
internal sealed class SqliteModelCustomizer(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
#pragma warning restore EF1001
{
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            if (property.ClrType == typeof(DateTimeOffset) || property.ClrType == typeof(DateTimeOffset?))
            {
                property.SetValueConverter(new DateTimeOffsetToBinaryConverter());
            }
        }
    }
}

/// <summary>Counts the SQL commands executed, to detect N+1 query patterns in tests.</summary>
internal sealed class CommandCounter : DbCommandInterceptor
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Reset() => Interlocked.Exchange(ref _count, 0);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    [SuppressMessage("Design", "CA1062:Validate arguments of public methods", Justification = "Interceptor contract")]
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
