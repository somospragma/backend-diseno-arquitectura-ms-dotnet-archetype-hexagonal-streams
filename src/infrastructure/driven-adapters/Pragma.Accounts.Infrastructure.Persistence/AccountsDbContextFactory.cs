using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>
/// Design-time factory for <c>dotnet ef</c> (migrations add, migration bundle). It never connects to the database
/// to build the model; the connection string only matters when a bundle is executed.
/// </summary>
internal sealed class AccountsDbContextFactory : IDesignTimeDbContextFactory<AccountsDbContext>
{
    public AccountsDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Accounts") ?? "Host=localhost;Database=accounts_design";
        var options = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(connection)
            .UseSnakeCaseNamingConvention()
            .Options;
        return new AccountsDbContext(options);
    }
}
