using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Documents;

public enum SourceSystem
{
    Ksef = 1,
    ManualXml = 2,
    Erp = 3,
    Billing = 4,
}

public enum DocumentDirection
{
    Unknown = 0,
    Outgoing = 1, // company is Podmiot1 (seller)
    Incoming = 2, // company is Podmiot2 (buyer)
    ThirdParty = 3, // company appears as Podmiot3 / authorized subject
}

/// <summary>ERP-side posting state as exported by the ERP. Unknown is not "posted".</summary>
public enum ErpPostingState
{
    Unknown = 0,
    Buffer = 1,
    Posted = 2,
}

public sealed record DocumentLine(
    int LineNo,
    FieldValue<string> Description,
    FieldValue<decimal> Quantity,
    FieldValue<decimal> UnitNetPrice,
    FieldValue<decimal> NetAmount,
    FieldValue<string> VatRate,
    bool BeforeCorrection);

/// <summary>
/// Normalized, immutable view of a source document. Every field carries its provenance (source path) and status. Values marked
/// Derived are computed by InvoiceOS from source fields under the named derivation version and are never presented as source data.
/// </summary>
public sealed record NormalizedDocument
{
    public required SourceSystem Source { get; init; }
    public required string SchemaVersion { get; init; }
    public required string ParserVersion { get; init; }
    public FieldValue<string> KsefNumber { get; init; }
    public FieldValue<string> InvoiceNumber { get; init; }
    public FieldValue<string> DocumentType { get; init; }
    public FieldValue<string> IssuerNip { get; init; }
    public FieldValue<string> IssuerName { get; init; }
    public FieldValue<string> BuyerNip { get; init; }
    public FieldValue<string> BuyerName { get; init; }
    public FieldValue<DateOnly> IssueDate { get; init; }
    public FieldValue<DateOnly> SaleDate { get; init; }
    public FieldValue<string> Currency { get; init; }
    /// <summary>Derived: sum of present P_13_* fields (derivation DERIVE-NET-SUM-v1).</summary>
    public FieldValue<decimal> NetTotalDerived { get; init; }
    /// <summary>Derived: sum of present P_14_* fields excluding *W foreign-currency fields (DERIVE-VAT-SUM-v1).</summary>
    public FieldValue<decimal> VatTotalDerived { get; init; }
    /// <summary>Source: P_15 (or the ERP export's gross column).</summary>
    public FieldValue<decimal> GrossTotal { get; init; }
    public IReadOnlyList<string> CorrectedKsefNumbers { get; init; } = [];
    public IReadOnlyList<string> CorrectedInvoiceNumbers { get; init; } = [];
    public IReadOnlyList<DocumentLine> Lines { get; init; } = [];
    public DocumentDirection Direction { get; init; }
    public ErpPostingState PostingState { get; init; }
    public bool OutOfKsefScope { get; init; }
    public IReadOnlyList<ValidationIssue> Issues { get; init; } = [];
}
