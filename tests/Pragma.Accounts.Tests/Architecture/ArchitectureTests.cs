using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Api;
using Pragma.Accounts.Infrastructure.Cache;
using Pragma.Accounts.Infrastructure.CreditScore;
using Pragma.Accounts.Infrastructure.EventStream;
using Pragma.Accounts.Infrastructure.Helpers;
using Pragma.Accounts.Infrastructure.Messaging;
using Pragma.Accounts.Infrastructure.Persistence;
using static ArchUnitNET.Fluent.ArchRuleDefinition;
using Assembly = System.Reflection.Assembly;
using Type = System.Type;

namespace Pragma.Accounts.Tests.Architecture;

/// <summary>Hexagonal architecture rules (equivalent to ArchUnit in the Java archetypes).</summary>
public sealed class ArchitectureTests
{
    private static readonly Assembly ModelAssembly = typeof(Account).Assembly;
    private static readonly Assembly PortsAssembly = typeof(IAccountRepository).Assembly;
    private static readonly Assembly UseCasesAssembly = typeof(CreateAccountUseCase).Assembly;

    private static readonly Assembly[] DrivenAdapters =
    [
        typeof(PersistenceServiceCollectionExtensions).Assembly,
        typeof(CacheOptions).Assembly,
        typeof(ServiceBusOptions).Assembly,
        typeof(CreditScoreOptions).Assembly,
        typeof(EventStreamOptions).Assembly,
    ];

    private static readonly Assembly EntryPointAssembly = typeof(AccountEndpoints).Assembly;
    private static readonly Assembly HelpersAssembly = typeof(DataMasker).Assembly;

    private static readonly ArchUnitNET.Domain.Architecture Arch = new ArchLoader()
        .LoadAssemblies([ModelAssembly, PortsAssembly, UseCasesAssembly, EntryPointAssembly, HelpersAssembly, .. DrivenAdapters])
        .Build();

    private static readonly IObjectProvider<IType> Domain =
        Types().That().ResideInAssembly(ModelAssembly, PortsAssembly, UseCasesAssembly).As("Domain");

    private static readonly IObjectProvider<IType> Infrastructure =
        Types().That().ResideInAssembly(EntryPointAssembly, [HelpersAssembly, .. DrivenAdapters]).As("Infrastructure");

    [Fact]
    public void Domain_DoesNotDependOnInfrastructure() =>
        AssertRule(Types().That().Are(Domain).Should().NotDependOnAny(Infrastructure));

    [Fact]
    public void Model_DoesNotDependOnPortsOrUseCases() =>
        AssertRule(Types().That().ResideInAssembly(ModelAssembly).Should()
            .NotDependOnAny(Types().That().ResideInAssembly(PortsAssembly, UseCasesAssembly)));

    [Fact]
    public void EntryPoint_DoesNotDependOnDrivenAdapters() =>
        AssertRule(Types().That().ResideInAssembly(EntryPointAssembly).Should()
            .NotDependOnAny(Types().That().ResideInAssembly(DrivenAdapters[0], DrivenAdapters[1..])));

    [Fact]
    public void DrivenAdapters_DoNotDependOnEachOther()
    {
        foreach (var adapter in DrivenAdapters)
        {
            var others = DrivenAdapters.Where(a => a != adapter).ToArray();
            AssertRule(Types().That().ResideInAssembly(adapter).Should()
                .NotDependOnAny(Types().That().ResideInAssembly(others[0], others[1..])));
        }
    }

    [Fact]
    public void DrivenAdapters_DoNotDependOnTheEntryPoint() =>
        AssertRule(Types().That().ResideInAssembly(DrivenAdapters[0], DrivenAdapters[1..]).Should()
            .NotDependOnAny(Types().That().ResideInAssembly(EntryPointAssembly)));

    [Fact]
    public void Ports_AreInterfaces()
    {
        // Revision and Versioned<T> are the only data types of the ports: they carry the persistence token of a port call.
        var concrete = PortsAssembly.GetExportedTypes().Where(t => !t.IsInterface).Except([typeof(Revision), typeof(Versioned<>)]);

        Assert.Empty(concrete);
    }

    [Fact]
    public void UseCases_AreSealed() =>
        AssertRule(Classes().That().ResideInAssembly(UseCasesAssembly).And().HaveNameEndingWith("UseCase").Should().BeSealed());

    /// <summary>A use case never calls another use case: composition goes through domain services or new use cases.</summary>
    [Fact]
    public void UseCases_DoNotDependOnEachOther()
    {
        foreach (var useCase in UseCasesAssembly.GetTypes().Where(t => t.Name.EndsWith("UseCase", StringComparison.Ordinal) && t.IsPublic))
        {
            var dependencies = useCase.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType)
                .Concat(useCase.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public).Select(f => f.FieldType));
            Assert.DoesNotContain(dependencies, type => type.Name.EndsWith("UseCase", StringComparison.Ordinal));
        }
    }

    /// <summary>The domain references only the base class library: no frameworks.</summary>
    [Fact]
    public void Domain_ReferencesOnlyBaseClassLibraryAndItself()
    {
        string[] allowed = ["System", "Microsoft.Win32", "netstandard", "Pragma.Accounts.Domain"];
        var offending = new[] { ModelAssembly, PortsAssembly, UseCasesAssembly }
            .SelectMany(a => a.GetReferencedAssemblies().Select(r => $"{a.GetName().Name} -> {r.Name}"))
            .Where(r => !allowed.Any(prefix => r.Split(" -> ")[1].StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();
        Assert.Empty(offending);
    }

    // ---- Naming by role (NOM-O-001): the build fails when a type does not follow its role suffix ----

    [Fact]
    public void Ports_StartWithI() =>
        AssertRule(Interfaces().That().ResideInAssembly(PortsAssembly).Should().HaveNameStartingWith("I"));

    [Fact]
    public void UseCaseClasses_EndWithUseCase()
    {
        var publicClasses = UseCasesAssembly.GetTypes().Where(t => t is { IsClass: true, IsPublic: true } && !t.IsAbstract && !(t.IsSealed && t.IsAbstract));
        Assert.All(publicClasses.Where(t => !t.IsSealed || t.GetConstructors().Length > 0), type => Assert.EndsWith("UseCase", type.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void GatewayImplementations_EndWithGateway() =>
        AssertImplementers([typeof(ICreditScoreGateway)], "Gateway");
    [Fact]
    public void RepositoryImplementations_EndWithRepository() =>
        AssertImplementers([typeof(IAccountRepository)], "Repository");

    [Fact]
    public void CacheImplementations_EndWithCacheOrCacheGateway() =>
        AssertImplementers([typeof(ICacheGateway)], "Cache", "CacheGateway");

    [Fact]
    public void PublisherImplementations_EndWithPublisher() =>
        AssertImplementers([typeof(IEventPublisher)], "Publisher");

    [Fact]
    public void StoreImplementations_EndWithStore() =>
        AssertImplementers([typeof(IOutboxStore), typeof(IIdempotencyStore)], "Store");

    [Fact]
    public void UnitOfWorkImplementations_EndWithUnitOfWork() =>
        AssertImplementers([typeof(IUnitOfWork)], "UnitOfWork");

    [Fact]
    public void EventHubImplementations_EndWithHub() =>
        AssertImplementers([typeof(IAccountEventStream), typeof(IEventBroadcaster)], "Hub");

    [Fact]
    public void BackgroundServices_EndWithService() =>
        AssertAssignable(typeof(BackgroundService), "Service");

    [Fact]
    public void HealthChecks_EndWithHealthCheck() =>
        AssertAssignable(typeof(IHealthCheck), "HealthCheck");

    [Fact]
    public void Exceptions_EndWithException() =>
        AssertAssignable(typeof(Exception), "Exception");

    [Fact]
    public void EndpointFilters_EndWithFilter() =>
        AssertAssignable(typeof(Microsoft.AspNetCore.Http.IEndpointFilter), "Filter");

    [Fact]
    public void ExceptionHandlers_EndWithHandler() =>
        AssertAssignable(typeof(Microsoft.AspNetCore.Diagnostics.IExceptionHandler), "Handler");

    [Fact]
    public void ConfigurationClasses_EndWithOptionsOrSettings()
    {
        var configured = AllTypes().Where(t => t is { IsClass: true } && t.GetField("Section", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static) is not null);
        Assert.NotEmpty(configured);
        Assert.All(configured, type => Assert.True(
            type.Name.EndsWith("Options", StringComparison.Ordinal) || type.Name.EndsWith("Settings", StringComparison.Ordinal),
            $"{type.FullName} declares a configuration Section but is not named *Options or *Settings"));
    }

    [Fact]
    public void EndpointMappers_AreStaticClassesNamedEndpoints()
    {
        var mappers = AllTypes().Where(t => t is { IsAbstract: true, IsSealed: true }
            && t.GetMethods().Any(m => m.IsStatic && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(IEndpointRouteBuilder)));
        Assert.All(mappers, type => Assert.True(
            type.Name.EndsWith("Endpoints", StringComparison.Ordinal) || type.Name.EndsWith("Extensions", StringComparison.Ordinal),
            $"{type.FullName} maps routes and must be named *Endpoints or *Extensions"));
    }

    [Fact]
    public void Middlewares_EndWithMiddleware()
    {
        var middlewares = AllTypes().Where(t => t.GetMethod("InvokeAsync") is not null && t.GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(Microsoft.AspNetCore.Http.RequestDelegate))));
        Assert.NotEmpty(middlewares);
        Assert.All(middlewares, type => Assert.EndsWith("Middleware", type.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void ServiceCollectionExtensions_AreStaticAndNamedExtensions()
    {
        var registrations = AllTypes().Where(t => t.GetMethods().Any(m => m.IsStatic
            && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection)));
        Assert.All(registrations, type =>
        {
            Assert.True(type.IsAbstract && type.IsSealed, $"{type.FullName} must be a static class");
            Assert.True(
                type.Name.EndsWith("Extensions", StringComparison.Ordinal) || type.Name.EndsWith("Registration", StringComparison.Ordinal) || type.Name == nameof(OpenApiSetup),
                $"{type.FullName} registers services and must be named *Extensions or *Registration");
        });
    }

    [Fact]
    public void ErrorCatalog_IsInTheDomainAndEveryCodeFollowsTheFormat()
    {
        var codes = typeof(ErrorCatalog).GetFields().Where(f => f.FieldType == typeof(ErrorCode)).Select(f => ((ErrorCode)f.GetValue(null)!).Code).ToList();
        Assert.NotEmpty(codes);
        Assert.All(codes, code => Assert.Matches(@"^ACC-\d{3}-\d{3}$", code));
        Assert.Equal(codes.Count, codes.Distinct().Count());
    }

    private static IEnumerable<Type> AllTypes() =>
        ((Assembly[])[ModelAssembly, PortsAssembly, UseCasesAssembly, EntryPointAssembly, HelpersAssembly, .. DrivenAdapters])
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.Name.StartsWith('<') && t.GetCustomAttributes(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false).Length == 0);

    private static void AssertImplementers(Type[] contracts, params string[] suffixes)
    {
        var implementers = AllTypes().Where(t => t is { IsClass: true, IsAbstract: false } && contracts.Any(c => c.IsAssignableFrom(t))).ToList();
        Assert.NotEmpty(implementers);
        Assert.All(implementers, type => Assert.True(
            suffixes.Any(suffix => type.Name.EndsWith(suffix, StringComparison.Ordinal)),
            $"{type.FullName} implements {string.Join('/', contracts.Select(c => c.Name))} and must end with {string.Join(" or ", suffixes)}"));
    }

    private static void AssertAssignable(Type baseType, string suffix)
    {
        var types = AllTypes().Where(t => t is { IsClass: true, IsAbstract: false } && baseType.IsAssignableFrom(t) && t != baseType).ToList();
        Assert.NotEmpty(types);
        Assert.All(types, type => Assert.True(
            type.Name.EndsWith(suffix, StringComparison.Ordinal),
            $"{type.FullName} is a {baseType.Name} and must end with {suffix}"));
    }

    private static void AssertRule(IArchRule rule)
    {
        var violations = rule.Evaluate(Arch).Where(r => !r.Passed).Select(r => r.Description).ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }
}
