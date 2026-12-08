using System.Xml;
using System.Xml.Linq;

namespace InvoiceOS.Domain.Common;

/// <summary>Hardened XML loading: DTD prohibited (no XXE / entity expansion), no external resolver, bounded document size.</summary>
public static class SafeXml
{
    public const long DefaultMaxCharacters = 20 * 1024 * 1024;

    public static XmlReaderSettings ReaderSettings(long maxCharacters = DefaultMaxCharacters) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = maxCharacters,
        MaxCharactersFromEntities = 0,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CloseInput = false,
        Async = false,
    };

    /// <summary>Loads XML or throws <see cref="DomainException"/> with code XML_REJECTED. Exception messages are generic to avoid
    /// echoing document content.</summary>
    public static XDocument Load(Stream stream, long maxCharacters = DefaultMaxCharacters)
    {
        try
        {
            using var reader = XmlReader.Create(stream, ReaderSettings(maxCharacters));
            return XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new DomainException("XML_REJECTED", ClassifyXmlError(ex));
        }
    }

    public static XDocument Load(byte[] bytes, long maxCharacters = DefaultMaxCharacters)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        return Load(ms, maxCharacters);
    }

    private static string ClassifyXmlError(XmlException ex)
    {
        var msg = ex.Message;
        if (msg.Contains("DTD", StringComparison.OrdinalIgnoreCase)) return "XML document contains a DTD, which is prohibited.";
        if (msg.Contains("MaxCharacters", StringComparison.OrdinalIgnoreCase) || msg.Contains("exceeds", StringComparison.OrdinalIgnoreCase))
            return "XML document exceeds the configured size limit.";
        return $"XML document is not well-formed (line {ex.LineNumber}).";
    }
}
