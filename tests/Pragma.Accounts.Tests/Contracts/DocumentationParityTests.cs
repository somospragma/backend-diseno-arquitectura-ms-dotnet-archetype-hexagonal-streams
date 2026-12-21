using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Sensitive;
using Pragma.Accounts.Infrastructure.Api;
using Pragma.Accounts.Tests.Support;

namespace Pragma.Accounts.Tests.Contracts;

/// <summary>Documentation and configuration parity: .env.example, README and appsettings cannot drift apart.</summary>
public sealed partial class DocumentationParityTests
{
    private static readonly string[] NotExposedAsEnvironmentVariables = ["Logging", "AllowedHosts"];

    private static readonly string[] ExternalVariables =
        ["ASPNETCORE_ENVIRONMENT", "ASPNETCORE_HTTP_PORTS", "OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_SERVICE_NAME", "APPLICATIONINSIGHTS_CONNECTION_STRING"];

    private static IEnumerable<string> SettingKeys()
    {
        var settings = JsonNode.Parse(File.ReadAllText(RepoPaths.Combine("src", "application", "Pragma.Accounts.Application", "appsettings.json")))!.AsObject();
        return Flatten(settings, string.Empty)
            .Where(k => !NotExposedAsEnvironmentVariables.Any(p => k.StartsWith(p, StringComparison.Ordinal)))
            .Distinct();
    }

    private static IEnumerable<string> Flatten(JsonNode node, string prefix)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    foreach (var key in Flatten(child!, prefix.Length == 0 ? name : $"{prefix}__{name}"))
                    {
                        yield return key;
                    }
                }

                break;
            default:
                // Arrays and scalars are one variable (arrays are indexed in the environment: Name__0, Name__1).
                yield return prefix;
                break;
        }
    }

    private static HashSet<string> EnvExampleVariables() =>
        File.ReadAllLines(RepoPaths.Combine(".env.example"))
            .Select(line => line.TrimStart('#', ' '))
            .Select(line => EnvVariable().Match(line))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void EveryAppSetting_IsDocumentedInEnvExample()
    {
        var documented = EnvExampleVariables();
        var missing = SettingKeys().Where(k => !documented.Contains(k)).ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void EveryEnvExampleVariable_IsAnAppSettingOrAKnownPlatformVariable()
    {
        var known = SettingKeys().Concat(ExternalVariables).ToHashSet(StringComparer.Ordinal);
        var unknown = EnvExampleVariables().Where(v => !known.Contains(v) && !v.StartsWith("Logging__", StringComparison.Ordinal) && v != "AllowedHosts").ToList();
        Assert.Empty(unknown);
    }

    [Fact]
    public void ReadmeEnvironmentVariableTable_ListsEverySetting()
    {
        var readme = File.ReadAllText(RepoPaths.Combine("README.md"));
        var missing = SettingKeys().Concat(ExternalVariables).Where(k => !readme.Contains($"`{k}`", StringComparison.Ordinal)).ToList();
        Assert.Empty(missing);
    }

    [Theory]
    [InlineData("## Descripcion")]
    [InlineData("## Estructura")]
    [InlineData("## Variables de entorno")]
    [InlineData("## Comandos")]
    [InlineData("## Endpoints")]
    [InlineData("## Seguridad")]
    [InlineData("## Notas operativas")]
    [InlineData("## Documentacion")]
    public void Readme_HasTheMandatorySections(string heading) =>
        Assert.Contains(heading, File.ReadAllText(RepoPaths.Combine("README.md")), StringComparison.Ordinal);

    [Theory]
    [InlineData("docs/glosario.md")]
    [InlineData("docs/threat-model.md")]
    [InlineData("docs/asyncapi.yaml")]
    [InlineData("docs/api-compatibility.md")]
    [InlineData("docs/error-catalog.md")]
    [InlineData("docs/sensitive-data-catalog.md")]
    [InlineData("docs/adr/README.md")]
    [InlineData("docs/adr/0001-arquitectura-hexagonal.md")]
    [InlineData("docs/adr/0002-azure-service-bus-y-outbox.md")]
    [InlineData("docs/adr/0003-autenticacion-microsoft-entra-id.md")]
    [InlineData("docs/adr/0004-soft-delete-y-concurrencia-optimista.md")]
    [InlineData("docs/adr/0005-streams-channels-y-sse.md")]
    [InlineData("docs/runbooks/dependencia-caida.md")]
    [InlineData("docs/runbooks/dlq-outbox.md")]
    [InlineData("docs/runbooks/rotacion-de-secretos.md")]
    [InlineData("docs/runbooks/rollback.md")]
    [InlineData("docs/runbooks/incidentes.md")]
    [InlineData("docs/runbooks/migrations.md")]
    [InlineData("docs/schemas/account-event.v1.schema.json")]
    [InlineData("docs/openapi/accounts.v1.json")]
    [InlineData("tests/load/accounts.js")]
    public void RequiredDocumentationArtifacts_Exist(string relativePath) =>
        Assert.True(File.Exists(RepoPaths.Combine(relativePath.Split('/'))), $"{relativePath} is missing");

    [Fact]
    public void EverySensitiveProperty_IsListedInTheCatalog()
    {
        var catalog = File.ReadAllText(RepoPaths.Combine("docs", "sensitive-data-catalog.md"));
        var sensitive = new[] { typeof(Account).Assembly, typeof(AccountResponse).Assembly }
            .SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetProperties().Select(p => (Type: t, Property: p)))
            .Where(x => x.Property.GetCustomAttributes(typeof(SensitiveAttribute), true).Length > 0)
            .Select(x => $"{x.Type.Name}.{x.Property.Name}")
            .ToList();

        Assert.NotEmpty(sensitive);
        Assert.All(sensitive, entry => Assert.Contains($"`{entry}`", catalog, StringComparison.Ordinal));
    }

    [Fact]
    public void ConventionalCommitScript_AcceptsAndRejectsTheRightMessages()
    {
        var script = RepoPaths.Combine("scripts", "check-conventions.sh");
        Assert.True(File.Exists(script));

        Assert.Equal(0, Run(script, "commit", "feat(accounts): add cursor pagination"));
        Assert.Equal(0, Run(script, "commit", "fix!: drop the legacy endpoint"));
        Assert.NotEqual(0, Run(script, "commit", "added some stuff"));
        Assert.NotEqual(0, Run(script, "commit", "Feat: capitalized type"));
        Assert.Equal(0, Run(script, "branch", "feat/cursor-pagination"));
        Assert.Equal(0, Run(script, "branch", "main"));
        Assert.NotEqual(0, Run(script, "branch", "my-random-branch"));
        Assert.NotEqual(0, Run(script, "branch", "Feat/Upper"));
    }

    private static int Run(string script, string kind, string value)
    {
        using var process = Process.Start(new ProcessStartInfo("bash")
        {
            ArgumentList = { script, kind, value },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        return process.ExitCode;
    }

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9_]*)=")]
    private static partial Regex EnvVariable();
}
