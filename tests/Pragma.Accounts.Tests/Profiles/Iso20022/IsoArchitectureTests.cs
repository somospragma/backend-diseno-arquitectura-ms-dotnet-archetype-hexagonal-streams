using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Iso20022;
namespace Pragma.Accounts.Tests.Profiles.Iso20022;
/// <summary>The ISO 20022 adapter is an anti-corruption layer: the domain never imports it and it only depends on the ports.</summary>
public sealed class IsoArchitectureTests
{
    private static readonly System.Reflection.Assembly IsoAssembly = typeof(Camt053Mapper).Assembly;
    [Fact]
    public void Domain_NeverReferencesTheIso20022Adapter()
    {
        var isoName = IsoAssembly.GetName().Name;
        var domain = new[] { typeof(Account).Assembly, typeof(IAccountRepository).Assembly, typeof(CreateAccountUseCase).Assembly };
        Assert.All(domain, assembly => Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name == isoName));
    }
    [Fact]
    public void Adapter_OnlyReferencesThePortsAndTheModel()
    {
        var referenced = IsoAssembly.GetReferencedAssemblies().Select(a => a.Name!).Where(n => n.StartsWith("Pragma.", StringComparison.Ordinal)).ToList();
        Assert.All(referenced, name => Assert.StartsWith("Pragma.Accounts.Domain.", name, StringComparison.Ordinal));
        Assert.DoesNotContain("Pragma.Accounts.Domain.UseCases", referenced);
    }
    [Fact]
    public void GatewayImplementations_EndWithGateway() =>
        Assert.All(
            IsoAssembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IBalanceStatementGateway).IsAssignableFrom(t)),
            type => Assert.EndsWith("Gateway", type.Name, StringComparison.Ordinal));
}
