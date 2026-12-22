using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
namespace Pragma.Accounts.Tests.Architecture;
/// <summary>Tactical DDD rules (ARQ-O-017) enforced by reflection over the domain assemblies.</summary>
public sealed class DddArchitectureTests
{
    private const string ModelNamespace = "Pragma.Accounts.Domain.Model";
    private const string PortsNamespace = "Pragma.Accounts.Domain.Ports";
    private const string UseCasesNamespace = "Pragma.Accounts.Domain.UseCases";
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Assembly ModelAssembly = typeof(Account).Assembly;
    private static readonly Assembly PortsAssembly = typeof(IAccountRepository).Assembly;
    private static readonly Assembly UseCasesAssembly = typeof(CreateAccountUseCase).Assembly;
    private static readonly Type[] DomainTypes = [.. ModelAssembly.GetTypes(), .. PortsAssembly.GetTypes(), .. UseCasesAssembly.GetTypes()];
    [Fact]
    public void ValueObjects_AreImmutable()
    {
        var valueObjects = ModelAssembly.GetTypes().Where(t => t != typeof(IValueObject) && typeof(IValueObject).IsAssignableFrom(t)).ToList();
        Assert.Contains(typeof(AccountId), valueObjects);
        Assert.Contains(typeof(Iban), valueObjects);
        Assert.All(valueObjects, type =>
        {
            Assert.True(type.IsValueType || type.GetMethod("<Clone>$") is not null, $"{type.FullName} must be a record or a readonly struct");
            Assert.All(type.GetFields(AllInstance), field => Assert.True(field.IsInitOnly, $"{type.FullName}.{field.Name} must be readonly"));
            Assert.All(type.GetProperties(), property => Assert.False(HasMutableSetter(property), $"{type.FullName}.{property.Name} has a public setter"));
        });
    }
    [Fact]
    public void AggregateRoots_HaveNoPublicSettersAndReferenceOtherRootsOnlyById()
    {
        var roots = ModelAssembly.GetTypes().Where(t => IsRoot(t)).ToList();
        Assert.Contains(typeof(Account), roots);
        Assert.All(roots, root =>
        {
            Assert.All(root.GetProperties(), property => Assert.False(HasMutableSetter(property), $"{root.FullName}.{property.Name} has a public setter"));
            var memberTypes = root.GetFields(AllInstance).Select(f => f.FieldType)
                .Concat(root.GetProperties(AllInstance).Select(p => p.PropertyType))
                .SelectMany(Leaves);
            Assert.DoesNotContain(memberTypes, type => IsRoot(type));
        });
    }
    /// <summary>The version belongs to persistence: no type of the model carries one (ADR 0004).</summary>
    [Fact]
    public void Model_CarriesNoVersionOrRevision()
    {
        var offenders = ModelAssembly.GetTypes()
            .SelectMany(t => t.GetMembers(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m is PropertyInfo or FieldInfo)
            .Where(m => Regex.IsMatch(m.Name, "^<?_?(row)?(version|revision|etag)(>k__BackingField)?$", RegexOptions.IgnoreCase))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .ToList();

        Assert.True(offenders.Count == 0, $"The domain model must not carry a version: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Repositories_OnlyExposeAggregateRootsValueObjectsAndCriteria()
    {
        var repositories = PortsAssembly.GetTypes().Where(t => t.IsInterface && t.Name.EndsWith("Repository", StringComparison.Ordinal)).ToList();
        Assert.Contains(typeof(IAccountRepository), repositories);
        foreach (var repository in repositories)
        {
            var signatureTypes = repository.GetMethods()
                .SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType))
                .SelectMany(Leaves);
            Assert.All(signatureTypes, type => Assert.True(
                IsAllowedInRepository(type),
                $"{repository.Name} exposes {type.FullName}: only aggregate roots, value objects, primitives and criteria are allowed"));
        }
    }
    [Fact]
    public void Contexts_DoNotDependOnEachOther()
    {
        var contexts = DomainTypes.Select(ContextOf).Where(c => c is not null).Distinct().ToList();
        Assert.NotEmpty(contexts);
        foreach (var type in DomainTypes.Where(t => ContextOf(t) is not null))
        {
            var own = ContextOf(type);
            var foreign = ReferencedTypes(type).Select(ContextOf).Where(c => c is not null && c != own).ToList();
            Assert.True(foreign.Count == 0, $"{type.FullName} (context {own}) depends on context {string.Join(',', foreign)}");
        }
    }
    [Fact]
    public void InnerEntities_AreNotUsedOutsideTheirAggregate()
    {
        var innerEntities = ModelAssembly.GetTypes().Where(t => IsEntity(t) && !IsRoot(t)).ToList();
        foreach (var entity in innerEntities)
        {
            var home = entity.Namespace;
            var outsiders = DomainTypes.Where(t => t.Namespace != home && ReferencedTypes(t).Contains(entity)).ToList();
            Assert.True(outsiders.Count == 0, $"{entity.FullName} is used outside its aggregate by {string.Join(',', outsiders.Select(t => t.Name))}");
        }
    }
    [Fact]
    public void Domain_FollowsTheContextAndAggregateFolders()
    {
        Assert.Equal("Pragma.Accounts.Domain.Model.Accounts.AccountAggregate", typeof(Account).Namespace);
        Assert.Equal("Pragma.Accounts.Domain.Ports.Accounts", typeof(IAccountRepository).Namespace);
        Assert.Equal("Pragma.Accounts.Domain.UseCases.Accounts", typeof(CreateAccountUseCase).Namespace);
        Assert.Equal("Pragma.Accounts.Domain.Model.SharedKernel", typeof(AggregateRoot<>).Namespace);
    }
    private static bool HasMutableSetter(PropertyInfo property) =>
        property.SetMethod is { IsPublic: true } setter
        && !setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit));
    private static bool Inherits(Type type, Type openGeneric)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == openGeneric)
            {
                return true;
            }
        }
        return false;
    }
    private static bool IsRoot(Type type) => !type.IsGenericTypeDefinition && Inherits(type, typeof(AggregateRoot<>));
    private static bool IsEntity(Type type) => !type.IsGenericTypeDefinition && Inherits(type, typeof(Entity<>));
    private static IEnumerable<Type> Leaves(Type type)
    {
        if (type.IsArray)
        {
            return Leaves(type.GetElementType()!);
        }
        return type.IsGenericType ? type.GetGenericArguments().SelectMany(Leaves) : [type];
    }
    private static bool IsAllowedInRepository(Type type) =>
        type == typeof(void) || type == typeof(Task) || type == typeof(string) || type == typeof(decimal) || type == typeof(CancellationToken)
        || type == typeof(DateTimeOffset) || type == typeof(Guid) || type.IsPrimitive
        || type == typeof(Revision)
        || typeof(IValueObject).IsAssignableFrom(type) || IsRoot(type)
        || type.Name.EndsWith("Criteria", StringComparison.Ordinal) || type.Name.EndsWith("PageRequest", StringComparison.Ordinal);
    /// <summary>Context of a type: first namespace segment after Model/Ports/UseCases, unless it is the shared kernel or a technical folder.</summary>
    private static string? ContextOf(Type type)
    {
        var ns = type.Namespace;
        foreach (var root in new[] { ModelNamespace, PortsNamespace, UseCasesNamespace })
        {
            if (ns is not null && ns.StartsWith(root + ".", StringComparison.Ordinal))
            {
                var segment = ns[(root.Length + 1)..].Split('.')[0];
                return segment is "SharedKernel" or "Exceptions" or "Sensitive" ? null : segment;
            }
        }
        return null;
    }
    private static IEnumerable<Type> ReferencedTypes(Type type)
    {
        const BindingFlags declared = AllInstance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var direct = new List<Type>();
        if (type.BaseType is not null)
        {
            direct.Add(type.BaseType);
        }
        direct.AddRange(type.GetInterfaces());
        direct.AddRange(type.GetFields(declared).Select(f => f.FieldType));
        direct.AddRange(type.GetProperties(declared).Select(p => p.PropertyType));
        foreach (var method in type.GetMethods(declared))
        {
            direct.Add(method.ReturnType);
            direct.AddRange(method.GetParameters().Select(p => p.ParameterType));
        }
        foreach (var constructor in type.GetConstructors(declared))
        {
            direct.AddRange(constructor.GetParameters().Select(p => p.ParameterType));
        }
        return direct.SelectMany(Leaves).Concat(direct.Where(t => t.IsGenericType).Select(t => t.GetGenericTypeDefinition())).Distinct();
    }
}
