using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FsCheck.Xunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Iso20022;
using Pragma.Accounts.Tests.Support;
namespace Pragma.Accounts.Tests.Profiles.Iso20022;
/// <summary>
/// ISO 20022 camt.053 profile for camt.053.001.13 (default) and camt.053.001.08 (CBPR+ clients): example-based tests (PBT-10)
/// next to the round-trip property (FIN-O-009), the version configuration and the validation against the official XSDs.
/// </summary>
public sealed class Camt053Tests
{
    private const string XsdMissing = "XSD oficial no presente: ver contracts/iso20022/README.md";
    private static readonly string[] BothVersions = ["13", "08"];
    private static readonly BalanceStatement Statement = new(
        Iban.Parse("GB82WEST12345698765432"),
        MonetaryAmount.Of(1234.56m, CurrencyCode.Parse("EUR")),
        new DateOnly(2026, 1, 15));
    public static TheoryData<string> Versions() => new() { "13", "08" };
    private static Camt053Mapper MapperOf(string version) => new(Camt053Schema.Of(version));
    private static XNamespace NamespaceOf(string version) => Camt053Schema.Of(version).Namespace;
    private static XDocument Valid(string version) => MapperOf(version).ToXml(Statement, "MSG-1", "STMT-1", TestData.Now);
    private static Camt053XsdValidator? ValidatorOf(string version) =>
        Camt053XsdValidator.TryCreate(Camt053Schema.Of(version), RepoPaths.Combine(Camt053Schema.Of(version).XsdRelativePath.Split('/')));
    private static ServiceProvider ProviderWith(string? version = null)
    {
        var values = new Dictionary<string, string?>();
        if (version is not null)
        {
            values["Iso20022:Camt053Version"] = version;
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestData.Now));
        services.AddIso20022BalanceStatements(configuration);
        return services.BuildServiceProvider();
    }
    [Fact]
    public void Schema_DefaultsToV13AndExposesTheNamespaceAndXsdOfEachVersion()
    {
        Assert.Equal("13", Camt053Schema.DefaultVersion);
        Assert.Same(Camt053Schema.V13, Camt053Schema.Of("13"));
        Assert.Same(Camt053Schema.V08, Camt053Schema.Of("08"));
        Assert.Equal("urn:iso:std:iso:20022:tech:xsd:camt.053.001.13", Camt053Schema.V13.Namespace);
        Assert.Equal("urn:iso:std:iso:20022:tech:xsd:camt.053.001.08", Camt053Schema.V08.Namespace);
        Assert.Equal("contracts/iso20022/camt.053.001.13.xsd", Camt053Schema.V13.XsdRelativePath);
        Assert.Equal("camt.053.001.08.xsd", Camt053Schema.V08.XsdFileName);
    }
    [Theory]
    [InlineData("14")]
    [InlineData("8")]
    [InlineData("")]
    [InlineData(null)]
    public void Schema_RejectsAnUnsupportedVersion(string? version) =>
        Assert.Throws<ArgumentException>(() => Camt053Schema.Of(version));
    [Theory]
    [MemberData(nameof(Versions))]
    public void ToXml_WritesTheMinimumFieldsOfTheStatement(string version)
    {
        var ns = NamespaceOf(version);
        var document = Valid(version);
        var stmt = document.Root!.Element(ns + "BkToCstmrStmt")!;
        Assert.Equal(Camt053Schema.Of(version).Namespace, document.Root.Name.NamespaceName);
        Assert.Equal("MSG-1", stmt.Element(ns + "GrpHdr")!.Element(ns + "MsgId")!.Value);
        Assert.Equal("2026-01-15T10:00:00Z", stmt.Element(ns + "GrpHdr")!.Element(ns + "CreDtTm")!.Value);
        var statement = stmt.Element(ns + "Stmt")!;
        Assert.Equal("STMT-1", statement.Element(ns + "Id")!.Value);
        Assert.Equal("GB82WEST12345698765432", statement.Element(ns + "Acct")!.Element(ns + "Id")!.Element(ns + "IBAN")!.Value);
        var balance = statement.Element(ns + "Bal")!;
        Assert.Equal("CLBD", balance.Element(ns + "Tp")!.Element(ns + "CdOrPrtry")!.Element(ns + "Cd")!.Value);
        Assert.Equal("1234.56", balance.Element(ns + "Amt")!.Value);
        Assert.Equal("EUR", balance.Element(ns + "Amt")!.Attribute("Ccy")!.Value);
        Assert.Equal("CRDT", balance.Element(ns + "CdtDbtInd")!.Value);
        Assert.Equal("2026-01-15", balance.Element(ns + "Dt")!.Element(ns + "Dt")!.Value);
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public void FromXml_ReadsBackTheStatement(string version) =>
        Assert.Equal(Statement, MapperOf(version).FromXml(Camt053Mapper.Parse(Valid(version).ToString())));
    [Fact]
    public void ToXml_RejectsBlankIds()
    {
        var mapper = MapperOf("13");
        Assert.Throws<ArgumentException>(() => mapper.ToXml(Statement, " ", "STMT-1", TestData.Now));
        Assert.Throws<ArgumentException>(() => mapper.ToXml(Statement, "MSG-1", "", TestData.Now));
        Assert.Throws<ArgumentNullException>(() => { _ = new Camt053Mapper(null!); });
    }
    [Theory]
    [InlineData("13", "BkToCstmrStmt")]
    [InlineData("13", "IBAN")]
    [InlineData("13", "Cd")]
    [InlineData("13", "CdtDbtInd")]
    [InlineData("13", "Amt")]
    [InlineData("13", "Dt")]
    [InlineData("08", "BkToCstmrStmt")]
    [InlineData("08", "IBAN")]
    [InlineData("08", "Cd")]
    [InlineData("08", "CdtDbtInd")]
    [InlineData("08", "Amt")]
    [InlineData("08", "Dt")]
    public void FromXml_RejectsDocumentsWithoutTheExpectedElements(string version, string removed)
    {
        var document = Valid(version);
        document.Descendants(NamespaceOf(version) + removed).First().Remove();
        var ex = Assert.Throws<BusinessException>(() => MapperOf(version).FromXml(document));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public void FromXml_RejectsDebitBalancesBadAmountsCurrenciesAndDates(string version)
    {
        var mapper = MapperOf(version);
        var ns = NamespaceOf(version);
        var debit = Valid(version);
        debit.Descendants(ns + "CdtDbtInd").Single().Value = "DBIT";
        Assert.Throws<BusinessException>(() => mapper.FromXml(debit));
        var amount = Valid(version);
        amount.Descendants(ns + "Amt").Single().Value = "abc";
        Assert.Throws<BusinessException>(() => mapper.FromXml(amount));
        var currency = Valid(version);
        currency.Descendants(ns + "Amt").Single().SetAttributeValue("Ccy", "ZZZ");
        Assert.Throws<BusinessException>(() => mapper.FromXml(currency));
        var date = Valid(version);
        date.Descendants(ns + "Bal").Single().Element(ns + "Dt")!.Element(ns + "Dt")!.Value = "15/01/2026";
        Assert.Throws<BusinessException>(() => mapper.FromXml(date));
        Assert.Throws<ArgumentNullException>(() => mapper.FromXml(null!));
    }
    [Theory]
    [InlineData("13", "08")]
    [InlineData("08", "13")]
    public void FromXml_RejectsAMessageOfTheOtherVersion(string mapperVersion, string messageVersion)
    {
        var ex = Assert.Throws<BusinessException>(() => MapperOf(mapperVersion).FromXml(Valid(messageVersion)));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
        Assert.Contains($"camt.053.001.{mapperVersion}", ex.Message, StringComparison.Ordinal);
    }
    [Fact]
    public void Parse_RejectsMalformedXmlAndDtds()
    {
        Assert.Throws<BusinessException>(() => Camt053Mapper.Parse("<Document>"));
        Assert.Throws<BusinessException>(() => Camt053Mapper.Parse("<!DOCTYPE d [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><d>&x;</d>"));
        Assert.Throws<ArgumentNullException>(() => Camt053Mapper.Parse(null!));
    }
    [Fact]
    public async Task Gateway_WritesAV13MessageByDefault_WithAnIdWithinTheMax35Limit()
    {
        var sink = new CapturingSink();
        IBalanceStatementGateway gateway = new Iso20022BalanceStatementGateway(sink, MapperOf("13"), new FakeTimeProvider(TestData.Now));
        await gateway.EmitAsync(Statement, TestContext.Current.CancellationToken);
        var (messageId, xml) = Assert.Single(sink.Messages);
        Assert.True(messageId.Length <= Camt053Mapper.MaxMessageIdLength);
        Assert.Equal(NamespaceOf("13") + "Document", Camt053Mapper.Parse(xml).Root!.Name);
        Assert.Equal(Statement, MapperOf("13").FromXml(Camt053Mapper.Parse(xml)));
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public async Task Registration_EmitsTheVersionConfiguredInIso20022Camt053Version(string version)
    {
        await using var provider = ProviderWith(version);
        var gateway = provider.GetRequiredService<IBalanceStatementGateway>();
        await gateway.EmitAsync(Statement, TestContext.Current.CancellationToken);
        Assert.IsType<Iso20022BalanceStatementGateway>(gateway);
        Assert.Equal(version, provider.GetRequiredService<Camt053Mapper>().Schema.Version);
    }
    [Fact]
    public async Task Registration_DefaultsToV13WhenTheVersionIsNotConfigured()
    {
        await using var provider = ProviderWith();
        Assert.Equal("13", provider.GetRequiredService<IOptions<Iso20022Options>>().Value.Camt053Version);
        Assert.Same(Camt053Schema.V13, provider.GetRequiredService<Camt053Mapper>().Schema);
        Assert.Throws<ArgumentNullException>(() => Iso20022ServiceCollectionExtensions.AddIso20022BalanceStatements(null!, new ConfigurationBuilder().Build()));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddIso20022BalanceStatements(null!));
    }
    [Theory]
    [InlineData("14")]
    [InlineData("8")]
    [InlineData("013")]
    [InlineData("abc")]
    public async Task Registration_FailsWhenTheConfiguredVersionIsInvalid(string version)
    {
        await using var provider = ProviderWith(version);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<Iso20022Options>>().Value);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IBalanceStatementGateway>());
    }
    [Fact]
    public void XsdValidator_IsNullWhenTheOfficialXsdIsNotPresent()
    {
        Assert.Null(Camt053XsdValidator.TryCreate(Camt053Schema.V13, Path.Combine(Path.GetTempPath(), "does-not-exist", "camt.053.001.13.xsd")));
        Assert.Throws<ArgumentNullException>(() => Camt053XsdValidator.TryCreate(null!, "x.xsd"));
        Assert.Throws<ArgumentException>(() => Camt053XsdValidator.TryCreate(Camt053Schema.V13, " "));
    }
    /// <summary>FIN-O-010: the generated message is valid against the official XSD of its version. Skipped (never passed) only if the XSD file is missing.</summary>
    [Theory]
    [MemberData(nameof(Versions))]
    public void Xsd_GeneratedMessageIsValidAgainstTheOfficialSchema(string version)
    {
        var validator = ValidatorOf(version);
        Assert.SkipWhen(validator is null, XsdMissing);
        Assert.Equal(version, validator!.Schema.Version);
        Assert.Empty(validator.Validate(Valid(version)));
        var yen = new BalanceStatement(Statement.Account, MonetaryAmount.Of(500m, CurrencyCode.Parse("JPY")), Statement.Date);
        Assert.Empty(validator.Validate(MapperOf(version).ToXml(yen, "MSG-2", "STMT-2", TestData.Now)));
        Assert.Throws<ArgumentNullException>(() => validator.Validate(null!));
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public void Xsd_RejectsAMessageWithoutMsgId(string version)
    {
        var validator = ValidatorOf(version);
        Assert.SkipWhen(validator is null, XsdMissing);
        var document = Valid(version);
        document.Descendants(NamespaceOf(version) + "MsgId").Remove();
        Assert.NotEmpty(validator!.Validate(document));
    }
    [Theory]
    [MemberData(nameof(Versions))]
    public void Xsd_RejectsAnInvalidCurrencyCode(string version)
    {
        var validator = ValidatorOf(version);
        Assert.SkipWhen(validator is null, XsdMissing);
        var document = Valid(version);
        document.Descendants(NamespaceOf(version) + "Amt").Single().SetAttributeValue("Ccy", "eur");
        Assert.NotEmpty(validator!.Validate(document));
    }
    [Theory]
    [InlineData("13", "08")]
    [InlineData("08", "13")]
    public void Xsd_RejectsAMessageOfTheOtherVersion(string validatorVersion, string messageVersion)
    {
        var validator = ValidatorOf(validatorVersion);
        Assert.SkipWhen(validator is null, XsdMissing);
        Assert.NotEmpty(validator!.Validate(Valid(messageVersion)));
    }
    [Fact]
    public void OfficialXsds_MatchTheChecksumsPinnedInSource()
    {
        var source = File.ReadAllText(RepoPaths.Combine("contracts", "iso20022", "SOURCE"));
        var entries = Regex.Matches(source, @"local:\s*(\S+)\s+sha256:\s*([0-9a-f]{64})");
        Assert.Equal(2, entries.Count);
        string[] expected = [Camt053Schema.V08.XsdFileName, Camt053Schema.V13.XsdFileName];
        Assert.Equal(expected, entries.Select(e => e.Groups[1].Value).Order(StringComparer.Ordinal));
        foreach (Match entry in entries)
        {
            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(RepoPaths.Combine("contracts", "iso20022", entry.Groups[1].Value))));
            Assert.Equal(entry.Groups[2].Value, actual);
        }
        Assert.Contains("ISO 20022 Message Definitions", source, StringComparison.Ordinal);
    }
    /// <summary>FIN-O-009: for every valid statement, FromXml(Parse(ToXml(x))) equals x, in camt.053.001.13 and camt.053.001.08.</summary>
    [Property]
    public void RoundTrip_EveryValidStatementSurvivesXmlInBothVersions(int ibanSeed, int currencySeed, int amountSeed, int dayOffset)
    {
        var currency = DomainGenerators.ValidCurrency(currencySeed);
        var statement = new BalanceStatement(
            DomainGenerators.ValidIban(ibanSeed),
            MonetaryAmount.Of(DomainGenerators.ValidAmount(amountSeed, currency), currency),
            new DateOnly(2000, 1, 1).AddDays(Math.Abs(dayOffset % 20000)));
        foreach (var version in BothVersions)
        {
            var mapper = MapperOf(version);
            var xml = mapper.ToXml(statement, "MSG", "STMT", TestData.Now).ToString();
            Assert.Equal(statement, mapper.FromXml(Camt053Mapper.Parse(xml)));
        }
    }
    private sealed class CapturingSink : IStatementXmlSink
    {
        public List<(string MessageId, string Xml)> Messages { get; } = [];
        public Task WriteAsync(string messageId, string xml, CancellationToken cancellationToken)
        {
            Messages.Add((messageId, xml));
            return Task.CompletedTask;
        }
    }
}
