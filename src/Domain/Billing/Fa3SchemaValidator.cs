using System.Reflection;
using System.Xml;
using System.Xml.Schema;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Billing;

/// <summary>
/// Validates XML against the official MF FA(3) XSD (schemat_FA(3)_v1-0E.xsd with base schemas v10-0E) embedded in this assembly
/// from vendor/ksef-api-schemas (CIRFMF/ksef-api @ 5e35900a). Schema imports are resolved from embedded copies only: no network
/// access. XSD validity proves structure, not tax or accounting correctness.
/// </summary>
public static class Fa3SchemaValidator
{
    public const string SchemaId = "schemat_FA(3)_v1-0E";
    private static readonly Lazy<XmlSchemaSet> Schemas = new(LoadSchemas, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<ValidationIssue> Validate(byte[] xml)
    {
        var issues = new List<ValidationIssue>();
        var settings = SafeXml.ReaderSettings();
        settings.ValidationType = ValidationType.Schema;
        settings.Schemas = Schemas.Value;
        settings.ValidationFlags = XmlSchemaValidationFlags.ReportValidationWarnings;
        settings.ValidationEventHandler += (_, e) =>
        {
            if (issues.Count < 100)
                issues.Add(new ValidationIssue(e.Severity == XmlSeverityType.Error ? "XSD_ERROR" : "XSD_WARNING", $"line {e.Exception?.LineNumber}:{e.Exception?.LinePosition}", e.Message));
        };
        try
        {
            using var ms = new MemoryStream(xml, writable: false);
            using var reader = XmlReader.Create(ms, settings);
            while (reader.Read()) { }
        }
        catch (XmlException ex)
        {
            issues.Add(new ValidationIssue("XML_REJECTED", $"line {ex.LineNumber}", "Document is not well-formed or uses prohibited constructs."));
        }
        return issues;
    }

    private static XmlSchemaSet LoadSchemas()
    {
        var resolver = new EmbeddedSchemaResolver();
        var set = new XmlSchemaSet { XmlResolver = resolver };
        using var main = resolver.Open("schemat_FA(3)_v1-0E.xsd");
        using var reader = XmlReader.Create(main, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }, "embedded://schemas/" + Uri.EscapeDataString("schemat_FA(3)_v1-0E.xsd"));
        set.Add(XmlSchema.Read(reader, null)!);
        set.Compile();
        return set;
    }

    /// <summary>Resolves schema locations by file name to embedded resources only.</summary>
    private sealed class EmbeddedSchemaResolver : XmlResolver
    {
        private static readonly Assembly Asm = typeof(Fa3SchemaValidator).Assembly;
        private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
        {
            "schemat_FA(3)_v1-0E.xsd", "StrukturyDanych_v10-0E.xsd", "ElementarneTypyDanych_v10-0E.xsd", "KodyKrajow_v10-0E.xsd", "upo-v4-3.xsd",
        };

        public Stream Open(string fileName)
        {
            if (!Allowed.Contains(fileName)) throw new XmlException("Schema not allowlisted: " + fileName);
            return Asm.GetManifestResourceStream("InvoiceOS.Schemas." + fileName) ?? throw new XmlException("Embedded schema missing: " + fileName);
        }

        public override Uri ResolveUri(Uri? baseUri, string? relativeUri)
        {
            var name = (relativeUri ?? "").Split('/', '\\').Last();
            return new Uri("embedded://schemas/" + Uri.EscapeDataString(name));
        }

        public override object? GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn)
        {
            var name = Uri.UnescapeDataString(absoluteUri.AbsolutePath.Split('/').Last());
            return Open(name);
        }
    }
}
