using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using Json.Schema;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Tests.Support;

namespace Pragma.Accounts.Tests.Contracts;

/// <summary>
/// Contract tests of the published events: the committed JSON Schema must match what the code generates, the real
/// outbox payload must validate against it, and the AsyncAPI document must describe every channel. To accept an
/// intentional change regenerate with UPDATE_CONTRACTS=1 and review the diff (see docs/api-compatibility.md).
/// </summary>
public sealed class EventContractTests
{
    private const string SchemaPath = "docs/schemas/account-event.v1.schema.json";
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // Each test builds its own registry: the schema $id can only be registered once per registry.
    private static JsonSchema LoadSchema() =>
        JsonSchema.FromText(
            File.ReadAllText(RepoPaths.Combine("docs", "schemas", "account-event.v1.schema.json")),
            new BuildOptions { SchemaRegistry = new SchemaRegistry() });

    private static string Pretty(JsonNode node) => node.ToJsonString(Indented).ReplaceLineEndings("\n") + "\n";

    private static JsonNode BuildEventSchema()
    {
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (context, node) =>
            {
                if (node is not JsonObject obj)
                {
                    return node;
                }

                if (context.PropertyInfo is { Name: "type" })
                {
                    obj["enum"] = new JsonArray(AccountEventTypes.Created, AccountEventTypes.Updated, AccountEventTypes.Deleted);
                }

                if (context.PropertyInfo is { Name: "schemaVersion" })
                {
                    obj["type"] = "integer";
                    obj.Remove("pattern");
                    obj.Remove("default");
                    obj["const"] = AccountEvent.CurrentSchemaVersion;
                }

                if (context.PropertyInfo is { Name: "accountId" or "eventId" or "ownerId" })
                {
                    obj["minLength"] = 1;
                    obj["maxLength"] = 128;
                }

                if (context.TypeInfo.Type == typeof(AccountEvent))
                {
                    obj["additionalProperties"] = false;
                    obj["required"] = new JsonArray("accountId", "eventId", "type", "occurredAt", "ownerId", "schemaVersion");
                    obj["title"] = "AccountEvent";
                    obj["description"] = "Domain event about an account (schema version 1).";
                }

                return node;
            },
        };
        var schema = JsonSchemaExporter.GetJsonSchemaAsNode(WebOptions, typeof(AccountEvent), exporter).AsObject();
        var withHeader = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = "https://schemas.pragma.co/accounts/account-event.v1.schema.json",
        };
        foreach (var (name, value) in schema.ToList())
        {
            schema.Remove(name);
            withHeader[name] = value;
        }

        return withHeader;
    }

    [Fact]
    public void EventJsonSchema_MatchesTheCommittedContract()
    {
        var actual = Pretty(BuildEventSchema());
        var path = RepoPaths.Combine(SchemaPath.Split('/'));
        if (RepoPaths.UpdateContracts)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual);
        }

        Assert.True(File.Exists(path), $"{SchemaPath} is missing: generate it with UPDATE_CONTRACTS=1 dotnet test");
        Assert.True(
            File.ReadAllText(path).ReplaceLineEndings("\n") == actual,
            $"{SchemaPath} is out of date. Review the change and regenerate with UPDATE_CONTRACTS=1 dotnet test.");
    }

    [Theory]
    [InlineData(AccountEventTypes.Created)]
    [InlineData(AccountEventTypes.Updated)]
    [InlineData(AccountEventTypes.Deleted)]
    public void EverySerializedEvent_ValidatesAgainstTheCommittedSchema(string type)
    {
        var schema = LoadSchema();
        var payload = JsonSerializer.SerializeToElement(new AccountEvent("acc-1", "evt-1", type, TestData.Now, "owner-1"), WebOptions);

        var result = schema.Evaluate(payload, new EvaluationOptions { OutputFormat = OutputFormat.List });

        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData("""{"accountId":"a","eventId":"e","type":"ACCOUNT_CREATED","occurredAt":"2026-01-15T10:00:00+00:00","ownerId":"o"}""")]
    [InlineData("""{"accountId":"a","eventId":"e","type":"ACCOUNT_RENAMED","occurredAt":"2026-01-15T10:00:00+00:00","ownerId":"o","schemaVersion":1}""")]
    [InlineData("""{"accountId":"a","eventId":"e","type":"ACCOUNT_CREATED","occurredAt":"2026-01-15T10:00:00+00:00","ownerId":"o","schemaVersion":2}""")]
    [InlineData("""{"accountId":"a","eventId":"e","type":"ACCOUNT_CREATED","occurredAt":"2026-01-15T10:00:00+00:00","ownerId":"o","schemaVersion":1,"extra":true}""")]
    public void PayloadsThatBreakTheContract_AreRejectedBySchema(string json)
    {
        var schema = LoadSchema();

        var result = schema.Evaluate(JsonDocument.Parse(json).RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });

        Assert.False(result.IsValid);
    }

    [Fact]
    public void SchemaVersionConstant_MatchesTheMajorVersionInTheSchemaFileName() =>
        Assert.Equal(1, AccountEvent.CurrentSchemaVersion);

    [Fact]
    public void AsyncApi_DocumentsEveryEventTypeBothChannelsAndTheSchema()
    {
        var text = File.ReadAllText(RepoPaths.Combine("docs", "asyncapi.yaml"));

        Assert.Contains("asyncapi: ", text, StringComparison.Ordinal);
        foreach (var type in new[] { AccountEventTypes.Created, AccountEventTypes.Updated, AccountEventTypes.Deleted })
        {
            Assert.Contains(type, text, StringComparison.Ordinal);
        }

        Assert.Contains("schemaVersion", text, StringComparison.Ordinal);
        Assert.Contains("account-event.v1.schema.json", text, StringComparison.Ordinal);
        Assert.Contains("text/event-stream", text, StringComparison.Ordinal);
        Assert.Contains("amqps", text, StringComparison.Ordinal);
        Assert.Contains("/api/v1/accounts/events", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorCatalogDocument_ListsEveryCodeOfTheCatalog()
    {
        var document = File.ReadAllText(RepoPaths.Combine("docs", "error-catalog.md"));
        var codes = typeof(ErrorCatalog).GetFields()
            .Where(f => f.FieldType == typeof(ErrorCode))
            .Select(f => ((ErrorCode)f.GetValue(null)!).Code)
            .ToList();

        Assert.NotEmpty(codes);
        Assert.All(codes, code => Assert.Contains($"`{code}`", document, StringComparison.Ordinal));
    }

    [Fact]
    public void ErrorCodes_AreStable_AndNeverChange()
    {
        // These codes are published to consumers: changing one is a breaking change (see docs/api-compatibility.md).
        Assert.Equal("ACC-404-001", ErrorCatalog.AccountNotFound.Code);
        Assert.Equal("ACC-409-001", ErrorCatalog.AccountAlreadyExists.Code);
        Assert.Equal("ACC-412-001", ErrorCatalog.PreconditionFailed.Code);
        Assert.Equal("ACC-428-001", ErrorCatalog.PreconditionRequired.Code);
        Assert.Equal("ACC-429-001", ErrorCatalog.TooManyRequests.Code);
        Assert.Equal("ACC-503-002", ErrorCatalog.CreditScoreUnavailable.Code);
    }
}
