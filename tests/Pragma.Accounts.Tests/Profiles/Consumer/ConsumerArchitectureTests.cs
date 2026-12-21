using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Consumer;
namespace Pragma.Accounts.Tests.Profiles.Consumer;

public sealed class ConsumerArchitectureTests
{
    private static readonly System.Reflection.Assembly ConsumerAssembly = typeof(AccountEventMessageProcessor).Assembly;
    [Fact]
    public void Domain_NeverReferencesTheConsumerWorker()
    {
        var name = ConsumerAssembly.GetName().Name;
        var domain = new[] { typeof(Account).Assembly, typeof(IAccountRepository).Assembly, typeof(CreateAccountUseCase).Assembly };
        Assert.All(domain, assembly => Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name == name));
    }
    [Fact]
    public void Worker_DoesNotDependOnDrivenAdaptersOrTheRestEntryPoint()
    {
        var referenced = ConsumerAssembly.GetReferencedAssemblies().Select(a => a.Name!).Where(n => n.StartsWith("Pragma.Accounts.Infrastructure.", StringComparison.Ordinal));
        Assert.All(referenced, name => Assert.Equal("Pragma.Accounts.Infrastructure.Helpers", name));
    }
    [Fact]
    public void BackgroundServices_EndWithService() =>
        Assert.All(
            ConsumerAssembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(Microsoft.Extensions.Hosting.BackgroundService).IsAssignableFrom(t)),
            type => Assert.EndsWith("Service", type.Name, StringComparison.Ordinal));
    [Fact]
    public void StoreAndProjectionImplementations_FollowTheRoleSuffix()
    {
        Assert.EndsWith("Store", typeof(IdempotencyProcessedMessageStore).Name, StringComparison.Ordinal);
        Assert.EndsWith("Projection", typeof(LoggingAccountEventProjection).Name, StringComparison.Ordinal);
    }
}
