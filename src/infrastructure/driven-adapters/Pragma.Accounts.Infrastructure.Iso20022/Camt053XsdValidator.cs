using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
namespace Pragma.Accounts.Infrastructure.Iso20022;
/// <summary>
/// Validates a camt.053.001.xx document against the official XSD of its version (contracts/iso20022/camt.053.001.xx.xsd).
/// The XSDs are versioned with the archetype and pinned by checksum in contracts/iso20022/SOURCE. A validator is bound to one
/// <see cref="Camt053Schema"/>, so a document of another version is reported as invalid. <see cref="TryCreate"/> returns null
/// only when the file is missing, and then the XSD tests are skipped, never passed.
/// </summary>
public sealed class Camt053XsdValidator
{
    private readonly XmlSchemaSet _schemas;
    private Camt053XsdValidator(Camt053Schema schema, XmlSchemaSet schemas)
    {
        Schema = schema;
        _schemas = schemas;
    }
    /// <summary>The version this validator checks.</summary>
    public Camt053Schema Schema { get; }
    /// <summary>Loads the XSD of <paramref name="schema"/> from <paramref name="xsdPath"/>, or returns null when the file does not exist.</summary>
    public static Camt053XsdValidator? TryCreate(Camt053Schema schema, string xsdPath)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(xsdPath);
        if (!File.Exists(xsdPath))
        {
            return null;
        }
        var schemas = new XmlSchemaSet { XmlResolver = null };
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(xsdPath, settings);
        schemas.Add(schema.Namespace, reader);
        schemas.Compile();
        return new Camt053XsdValidator(schema, schemas);
    }
    /// <summary>Validation errors of the document (empty when it is valid).</summary>
    public IReadOnlyList<string> Validate(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var errors = new List<string>();
        // Un documento de otro namespace no es error para XmlSchemaSet (solo un aviso de "sin informacion de schema"):
        // se exige explicitamente el namespace de la version.
        var rootNamespace = document.Root?.Name.NamespaceName;
        if (!string.Equals(rootNamespace, Schema.Namespace, StringComparison.Ordinal))
        {
            errors.Add($"Unexpected namespace '{rootNamespace}': expected '{Schema.Namespace}'");
            return errors;
        }
        document.Validate(_schemas, (_, args) => errors.Add(args.Message));
        return errors;
    }
}
