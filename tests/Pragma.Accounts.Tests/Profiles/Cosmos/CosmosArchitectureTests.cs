using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Cosmos;
namespace Pragma.Accounts.Tests.Profiles.Cosmos;

public sealed class CosmosArchitectureTests
{
    private static readonly System.Reflection.Assembly CosmosAssembly = typeof(CosmosOptions).Assembly;
    [Fact]
    public void Domain_NeverReferencesTheCosmosAdapter()
    {
        var name = CosmosAssembly.GetName().Name;
        var domain = new[] { typeof(Account).Assembly, typeof(IAccountRepository).Assembly, typeof(CreateAccountUseCase).Assembly };
        Assert.All(domain, assembly => Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name == name));
    }
    [Fact]
    public void Adapter_DoesNotDependOnOtherAdaptersOrEntryPoints() =>
        Assert.DoesNotContain(
            CosmosAssembly.GetReferencedAssemblies(),
            reference => reference.Name!.StartsWith("Pragma.Accounts.Infrastructure.", StringComparison.Ordinal));
    [Fact]
    public void Implementations_FollowTheRoleSuffixes()
    {
        var types = CosmosAssembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false });
        Assert.All(types.Where(t => typeof(IAccountRepository).IsAssignableFrom(t)), t => Assert.EndsWith("Repository", t.Name, StringComparison.Ordinal));
        Assert.All(types.Where(t => typeof(IIdempotencyStore).IsAssignableFrom(t)), t => Assert.EndsWith("Store", t.Name, StringComparison.Ordinal));
        Assert.All(types.Where(t => typeof(IUnitOfWork).IsAssignableFrom(t)), t => Assert.EndsWith("UnitOfWork", t.Name, StringComparison.Ordinal));
        Assert.All(types.Where(t => typeof(Exception).IsAssignableFrom(t)), t => Assert.EndsWith("Exception", t.Name, StringComparison.Ordinal));
    }
}
