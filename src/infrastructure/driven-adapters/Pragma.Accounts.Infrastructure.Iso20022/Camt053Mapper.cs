using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Infrastructure.Iso20022;

/// <summary>
/// Maps the <see cref="BalanceStatement"/> value object to and from an ISO 20022 camt.053.001.xx (BankToCustomerStatement) message,
/// limited to the closing booked balance (CLBD). One implementation serves every supported version: only the namespace
/// (<see cref="Camt053Schema"/>) changes. Stage 1 of the profile: LINQ to XML over the minimum subset of fields;
/// stage 2 (classes generated from the XSD) is described in docs/profiles.md.
/// </summary>
public sealed class Camt053Mapper
{
    public const string ClosingBookedBalance = "CLBD";
    public const string Credit = "CRDT";
    public const int MaxMessageIdLength = 35;

    private readonly XNamespace _ns;

    /// <summary>Creates a mapper for one camt.053.001.xx version.</summary>
    public Camt053Mapper(Camt053Schema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        Schema = schema;
        _ns = schema.Namespace;
    }

    /// <summary>The version this mapper reads and writes.</summary>
    public Camt053Schema Schema { get; }

    /// <summary>Parses XML text without DTD processing or external entities (XXE protection).</summary>
    public static XDocument Parse(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"The message is not well-formed XML: {ex.Message}");
        }
    }

    /// <summary>Builds the camt.053.001.xx document for one statement.</summary>
    public XDocument ToXml(BalanceStatement statement, string messageId, string statementId, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(statementId);
        return new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement(
                _ns + "Document",
                new XElement(
                    _ns + "BkToCstmrStmt",
                    new XElement(
                        _ns + "GrpHdr",
                        new XElement(_ns + "MsgId", messageId),
                        new XElement(_ns + "CreDtTm", createdAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))),
                    new XElement(
                        _ns + "Stmt",
                        new XElement(_ns + "Id", statementId),
                        new XElement(_ns + "Acct", new XElement(_ns + "Id", new XElement(_ns + "IBAN", statement.Account.Value))),
                        new XElement(
                            _ns + "Bal",
                            new XElement(_ns + "Tp", new XElement(_ns + "CdOrPrtry", new XElement(_ns + "Cd", ClosingBookedBalance))),
                            new XElement(
                                _ns + "Amt",
                                new XAttribute("Ccy", statement.Balance.Currency.Value),
                                statement.Balance.Amount.ToString(CultureInfo.InvariantCulture)),
                            new XElement(_ns + "CdtDbtInd", Credit),
                            new XElement(_ns + "Dt", new XElement(_ns + "Dt", statement.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))))));
    }

    /// <summary>Reads the closing booked balance of the first statement of a camt.053.001.xx document of this mapper's version.</summary>
    public BalanceStatement FromXml(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Root?.Name != _ns + "Document")
        {
            throw Invalid($"the root element is not Document in {Schema.Namespace}");
        }

        var statement = Descend(document.Root, "BkToCstmrStmt", "Stmt");
        var iban = Iban.Parse(Descend(statement, "Acct", "Id", "IBAN").Value);
        var balance = ClosingBalance(statement);
        var amountElement = Descend(balance, "Amt");
        var currency = CurrencyCode.Parse(amountElement.Attribute("Ccy")?.Value);
        var date = ParseDate(Descend(balance, "Dt", "Dt").Value);
        return new BalanceStatement(iban, MonetaryAmount.Of(ParseAmount(amountElement.Value), currency), date);
    }

    private static decimal ParseAmount(string text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ? amount : throw new BusinessException(ErrorCatalog.ValidationError, "Invalid camt.053 message: Amt is not a decimal number");

    private static DateOnly ParseDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : throw new BusinessException(ErrorCatalog.ValidationError, "Invalid camt.053 message: Dt/Dt is not a date (yyyy-MM-dd)");

    /// <summary>The closing booked (CLBD) credit balance of the statement.</summary>
    private XElement ClosingBalance(XElement statement)
    {
        var balance = statement.Elements(_ns + "Bal")
            .FirstOrDefault(b => b.Element(_ns + "Tp")?.Element(_ns + "CdOrPrtry")?.Element(_ns + "Cd")?.Value == ClosingBookedBalance)
            ?? throw Invalid("the statement has no CLBD balance");
        return Descend(balance, "CdtDbtInd").Value == Credit ? balance : throw Invalid("only credit (CRDT) balances are supported");
    }

    private XElement Descend(XElement? start, params string[] names)
    {
        var current = start ?? throw Invalid("the document is empty");
        foreach (var name in names)
        {
            current = current.Element(_ns + name) ?? throw Invalid($"the element {name} is missing");
        }

        return current;
    }

    private BusinessException Invalid(string reason) =>
        new(ErrorCatalog.ValidationError, $"Invalid {Schema.MessageName} message: {reason}");
}
