using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Infrastructure.Api.Bian;
using Pragma.Accounts.Tests.Support;
using YamlDotNet.RepresentationModel;
namespace Pragma.Accounts.Tests.Profiles.Bian;
/// <summary>Contract tests of the BIAN v14 profile against the pinned official files in contracts/bian (FIN-O-002, FIN-O-003, FIN-O-005).</summary>
public sealed class BianContractTests
{
    private static readonly string[] ExpectedOperations =
    [
        "POST /CurrentAccount/Initiate CurrentAccountFacility/Initiate",
        "PUT /CurrentAccount/{currentaccountid}/Update CurrentAccountFacility/Update",
        "PUT /CurrentAccount/{currentaccountid}/Control CurrentAccountFacility/Control",
        "GET /CurrentAccount/{currentaccountid}/Retrieve CurrentAccountFacility/Retrieve",
    ];
    [Fact]
    public void OfficialFiles_MatchTheChecksumsPinnedInSource()
    {
        var pinned = ReadPinnedChecksums();
        Assert.Equal(2, pinned.Count);
        foreach (var (local, sha256) in pinned)
        {
            var bytes = File.ReadAllBytes(RepoPaths.Combine(["contracts", "bian", .. local.Split('/')]));
            Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
    }
    [Fact]
    public void ExposedRoutes_AreExactlyTheFourCurrentAccountFacilityOperationsOfTheOfficialContract()
    {
        var exposed = ExposedOperations();
        Assert.Equal(ExpectedOperations.Order(StringComparer.Ordinal), exposed.Order(StringComparer.Ordinal));
        var paths = Child(Load("CurrentAccount.yaml").Children, "paths");
        foreach (var operation in exposed)
        {
            var parts = operation.Split(' ');
            var method = Child(Child(paths, parts[1]), parts[0].ToLowerInvariant());
            Assert.Equal(parts[2], Scalar(method.Children[new YamlScalarNode("operationId")]));
        }
    }
    [Fact]
    public void EveryPropertyOfTheDtos_ExistsInTheOfficialSchema()
    {
        var schemas = Child(Child(Load("CurrentAccount.yaml").Children, "components"), "schemas");
        var dtos = typeof(BianCurrentAccountEndpoints).Assembly.GetTypes()
            .Where(t => t is { IsPublic: true, IsAbstract: false } && t.GetProperties().Any(p => p.GetCustomAttribute<JsonPropertyNameAttribute>() is not null))
            .ToList();
        Assert.True(dtos.Count >= 6);
        foreach (var dto in dtos)
        {
            var official = Child(Child(schemas, dto.Name), "properties");
            foreach (var property in dto.GetProperties())
            {
                var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name;
                Assert.True(name is not null, $"{dto.Name}.{property.Name} has no [JsonPropertyName]");
                Assert.True(Has(official, name!), $"{dto.Name}.{name} is not a property of the official schema {dto.Name}");
            }
        }
    }
    [Fact]
    public void DomainEvents_MapToChannelsThatExistInTheOfficialAsyncApi()
    {
        var channels = Child(Load("asyncapi/CurrentAccount.yaml").Children, "channels");
        var opened = new AccountOpened(Guid.CreateVersion7(), TestData.Now, "acc-1", "owner-1");
        var updated = new AccountUpdated(Guid.CreateVersion7(), TestData.Now, "acc-1", "owner-1");
        var deleted = new AccountDeleted(Guid.CreateVersion7(), TestData.Now, "acc-1", "owner-1");
        Assert.Equal("CurrentAccountFacility/Created", BianMapper.ToChannel(opened));
        Assert.Equal("CurrentAccountFacility/Updated", BianMapper.ToChannel(updated));
        Assert.Null(BianMapper.ToChannel(deleted));
        Assert.True(Has(channels, BianMapper.ToChannel(opened)!));
        Assert.True(Has(channels, BianMapper.ToChannel(updated)!));
    }
    private static List<string> ExposedOperations()
    {
        var builder = WebApplication.CreateBuilder();
        var app = builder.Build();
        IEndpointRouteBuilder routes = app;
        routes.MapBianCurrentAccountEndpoints();
        return routes.DataSources.SelectMany(dataSource => dataSource.Endpoints).OfType<RouteEndpoint>()
            .Select(endpoint =>
            {
                var raw = endpoint.RoutePattern.RawText ?? string.Empty;
                Assert.StartsWith(BianCurrentAccountEndpoints.MountPrefix, raw, StringComparison.Ordinal);
                var method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single();
                var name = endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName;
                return $"{method} {raw[BianCurrentAccountEndpoints.MountPrefix.Length..]} {name}";
            })
            .ToList();
    }
    private static List<(string Local, string Sha256)> ReadPinnedChecksums()
    {
        var result = new List<(string, string)>();
        string? local = null;
        foreach (var line in File.ReadAllLines(RepoPaths.Combine("contracts", "bian", "SOURCE")))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("local:", StringComparison.Ordinal))
            {
                local = trimmed["local:".Length..].Trim();
            }
            else if (trimmed.StartsWith("sha256:", StringComparison.Ordinal) && local is not null)
            {
                result.Add((local, trimmed["sha256:".Length..].Trim()));
                local = null;
            }
        }
        return result;
    }
    private static YamlMappingNode Load(string relativePath)
    {
        var stream = new YamlStream();
        using var reader = new StreamReader(RepoPaths.Combine(["contracts", "bian", .. relativePath.Split('/')]));
        stream.Load(reader);
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }
    private static YamlMappingNode Child(IDictionary<YamlNode, YamlNode> parent, string key) => Child(parent[new YamlScalarNode(key)]);
    private static YamlMappingNode Child(YamlMappingNode parent, string key) => Child(parent.Children, key);
    private static YamlMappingNode Child(YamlNode node) => (YamlMappingNode)node;
    private static bool Has(YamlMappingNode parent, string key) => parent.Children.ContainsKey(new YamlScalarNode(key));
    private static string Scalar(YamlNode node) => ((YamlScalarNode)node).Value ?? string.Empty;
}
