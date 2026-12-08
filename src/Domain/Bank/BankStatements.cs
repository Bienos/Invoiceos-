using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Imports;

namespace InvoiceOS.Domain.Bank;

/// <param name="ExternalRef">Bank reference, or a content-based surrogate (camt.053 entries without any reference).</param>
/// <param name="Amount">Signed: credit (+), debit (−). Booked amount of the entry; never split per transaction detail.</param>
/// <param name="EndToEndIds">camt.053 end-to-end ids of the entry's transaction details ("NOTPROVIDED" is treated as absent).</param>
public sealed record BankTransaction(
    string ExternalRef,
    DateOnly BookingDate,
    decimal Amount,
    CurrencyCode Currency,
    string? CounterpartyName,
    string? CounterpartyAccount,
    string? RemittanceText,
    IReadOnlyList<string>? EndToEndIds,
    bool Reversal);

/// <summary>One account statement: a camt.053 <c>Stmt</c> with its own <c>Acct/Id/IBAN</c>, or the whole neutral CSV file (no account).</summary>
public sealed record BankStatementSection(string? AccountIban, IReadOnlyList<BankTransaction> Transactions);

public sealed record BankStatementParseResult(string Format, IReadOnlyList<BankStatementSection> Statements, IReadOnlyList<ValidationIssue> Issues)
{
    /// <summary>All transactions of all statements, in document order.</summary>
    public IReadOnlyList<BankTransaction> Transactions { get; } = [.. Statements.SelectMany(s => s.Transactions)];
}

/// <summary>Stored lengths of <c>app.bank_transactions</c>; longer values are rejected by the parsers, never truncated.</summary>
public static class BankTransactionLimits
{
    public const int MaxReference = 200;
    public const int MaxRemittance = 100_000;
}

/// <summary>
/// ISO 20022 Bank-to-Customer Statement (camt.053) reader. Supported namespaces: camt.053.001.02 and camt.053.001.08 (public ISO
/// 20022 message definitions). Only booked entries are imported, one transaction per <c>Ntry</c> (the booked amount); remittance
/// information and end-to-end ids are collected from every <c>TxDtls</c> of the entry. Bank-specific MT940 dialects are not supported
/// (fail closed). The product never initiates payments.
/// </summary>
public static class Camt053Parser
{
    public static readonly string[] SupportedNamespaces =
    [
        "urn:iso:std:iso:20022:tech:xsd:camt.053.001.02",
        "urn:iso:std:iso:20022:tech:xsd:camt.053.001.08",
    ];

    /// <summary>Prefix of content-based surrogate references (version 2: independent of the entry's position in the file).</summary>
    public const string SurrogatePrefix = "H2:";

    public static BankStatementParseResult Parse(byte[] xml)
    {
        var doc = SafeXml.Load(xml, maxCharacters: 100L * 1024 * 1024);
        var root = doc.Root ?? throw new DomainException("BANK_FORMAT_UNSUPPORTED", "Empty document.");
        var ns = root.Name.Namespace.NamespaceName;
        if (!SupportedNamespaces.Contains(ns)) throw new DomainException("BANK_FORMAT_UNSUPPORTED", "Unsupported bank statement format or version.");
        XNamespace n = ns;
        var issues = new List<ValidationIssue>();
        var sections = new List<BankStatementSection>();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var stmts = root.Element(n + "BkToCstmrStmt")?.Elements(n + "Stmt") ?? [];
        var entryNo = 0;
        foreach (var stmt in stmts)
        {
            var iban = Blank(stmt.Element(n + "Acct")?.Element(n + "Id")?.Element(n + "IBAN")?.Value);
            var txs = new List<BankTransaction>();
            foreach (var ntry in stmt.Elements(n + "Ntry"))
            {
                entryNo++;
                var path = $"/Stmt/Ntry[{entryNo}]";
                var sts = ntry.Element(n + "Sts");
                var status = sts?.Element(n + "Cd")?.Value ?? sts?.Value;
                if (status != "BOOK") continue; // pending/info entries are not imported as transactions
                var amtEl = ntry.Element(n + "Amt");
                if (amtEl is null || !DecimalText.TryParseStrict(amtEl.Value, out var amount) || amount < 0)
                {
                    issues.Add(new ValidationIssue("BANK_AMOUNT_INVALID", path + "/Amt", "Entry amount is missing or invalid."));
                    continue;
                }
                if (StoredAmount.Problem(amount) is { } amountProblem)
                {
                    issues.Add(new ValidationIssue("BANK_AMOUNT_" + amountProblem, path + "/Amt", "Entry amount cannot be stored exactly as numeric(18,2)."));
                    continue;
                }
                if (!CurrencyCode.TryParse(amtEl.Attribute("Ccy")?.Value, out var ccy))
                {
                    issues.Add(new ValidationIssue("BANK_CURRENCY_INVALID", path + "/Amt/@Ccy", "Entry currency is missing or invalid."));
                    continue;
                }
                var cdi = ntry.Element(n + "CdtDbtInd")?.Value;
                if (cdi is not ("CRDT" or "DBIT"))
                {
                    issues.Add(new ValidationIssue("BANK_DIRECTION_INVALID", path + "/CdtDbtInd", "Credit/debit indicator missing."));
                    continue;
                }
                if (BookingDate(ntry.Element(n + "BookgDt"), n) is not { } booking)
                {
                    issues.Add(new ValidationIssue("BANK_DATE_INVALID", path + "/BookgDt", "Booking date missing or invalid."));
                    continue;
                }

                // Batch-booked entries carry several TxDtls: the entry stays one transaction with the booked amount, and remittance
                // information and references are collected from every detail so that matching sees every invoice reference.
                var details = ntry.Elements(n + "NtryDtls").Elements(n + "TxDtls").ToList();
                var credit = cdi == "CRDT";
                var partyName = Single(details.Select(t =>
                {
                    var party = t.Element(n + "RltdPties")?.Element(n + (credit ? "Dbtr" : "Cdtr"));
                    return party?.Element(n + "Nm")?.Value ?? party?.Element(n + "Pty")?.Element(n + "Nm")?.Value;
                }));
                var partyAcct = Single(details.Select(t =>
                    t.Element(n + "RltdPties")?.Element(n + (credit ? "DbtrAcct" : "CdtrAcct"))?.Element(n + "Id")?.Element(n + "IBAN")?.Value));
                var ustrd = details.SelectMany(t => t.Element(n + "RmtInf")?.Elements(n + "Ustrd") ?? []).Select(u => u.Value).Where(u => u.Length > 0);
                var remittance = string.Join(" ", ustrd);
                if (string.IsNullOrEmpty(remittance)) remittance = ntry.Element(n + "AddtlNtryInf")?.Value ?? "";
                if (remittance.Length > BankTransactionLimits.MaxRemittance)
                {
                    issues.Add(new ValidationIssue("BANK_REMITTANCE_TOO_LONG", path + "/NtryDtls", $"Remittance information exceeds {BankTransactionLimits.MaxRemittance} characters."));
                    continue;
                }
                var endToEnd = details.Select(t => t.Element(n + "Refs")?.Element(n + "EndToEndId")?.Value.Trim())
                    .Where(v => !string.IsNullOrEmpty(v) && !string.Equals(v, "NOTPROVIDED", StringComparison.OrdinalIgnoreCase))
                    .Select(v => v!).Distinct(StringComparer.Ordinal).ToList();
                var reversal = ntry.Element(n + "RvslInd")?.Value is "true" or "1";
                var reference = Blank(ntry.Element(n + "AcctSvcrRef")?.Value) ?? Blank(ntry.Element(n + "NtryRef")?.Value)
                    ?? Blank(details.FirstOrDefault()?.Element(n + "Refs")?.Element(n + "AcctSvcrRef")?.Value);
                if (reference is null)
                {
                    // No bank reference: a surrogate derived from the entry's content (never from its position in the file), so
                    // re-imports of the same or an overlapping statement deduplicate. Identical entries on one account within one file
                    // are told apart by their occurrence number (1, 2, ...) among those identical entries.
                    var content = Hashing.StableKey("camt053-entry", iban, booking.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        DecimalText.Format2(amount), ccy.Value, cdi, reversal ? "1" : "0", remittance, string.Join('\n', endToEnd), partyName, partyAcct);
                    var occurrence = occurrences[content] = occurrences.GetValueOrDefault(content) + 1;
                    reference = SurrogatePrefix + Hashing.StableKey(content, occurrence.ToString(CultureInfo.InvariantCulture))[..32];
                }
                else if (reference.Length > BankTransactionLimits.MaxReference)
                {
                    issues.Add(new ValidationIssue("BANK_REF_INVALID", path, $"Bank reference exceeds {BankTransactionLimits.MaxReference} characters."));
                    continue;
                }
                txs.Add(new BankTransaction(reference, booking, credit ? amount : -amount, ccy, partyName, partyAcct, remittance, endToEnd, reversal));
            }
            sections.Add(new BankStatementSection(iban, txs));
        }
        return new BankStatementParseResult(ns.Split(':').Last(), sections, issues);
    }

    /// <summary><c>BookgDt/Dt</c> (xs:date), else the date part of <c>BookgDt/DtTm</c> (xs:dateTime) as written, i.e. the bank's local date.
    /// Anything that is not a valid date/date-time yields null (BANK_DATE_INVALID), never an exception.</summary>
    private static DateOnly? BookingDate(XElement? bookgDt, XNamespace n)
    {
        if (bookgDt?.Element(n + "Dt")?.Value is { } dt)
            return DateOnly.TryParseExact(dt.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        var dtTm = bookgDt?.Element(n + "DtTm")?.Value.Trim();
        if (dtTm is null || dtTm.Length < 11 || dtTm[10] != 'T') return null;
        try { _ = XmlConvert.ToDateTimeOffset(dtTm); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException) { return null; }
        return DateOnly.TryParseExact(dtTm[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v;

    /// <summary>The value when every detail that states one states the same value; otherwise (none, or several different) unknown.</summary>
    private static string? Single(IEnumerable<string?> values)
    {
        var distinct = values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).Take(2).ToList();
        return distinct.Count == 1 ? distinct[0] : null;
    }
}

/// <summary>Neutral bank CSV ("invoiceos.bank-neutral/1"): columns externalRef;bookingDate;amount;currency;counterpartyName;remittance.</summary>
public static class BankNeutralCsvParser
{
    public const string FormatId = "invoiceos.bank-neutral/1";

    public static BankStatementParseResult Parse(Stream csv, char delimiter = ';', char decimalSeparator = ',')
    {
        // Strict UTF-8: invalid bytes, UTF-16/UTF-32 and NUL characters fail with CSV_ENCODING_INVALID (a validated error).
        using var reader = new StrictUtf8TextReader(csv, 65536, leaveOpen: true);
        var r = new CsvStreamReader(reader, delimiter);
        var header = r.ReadRecord() ?? throw new DomainException("CSV_EMPTY", "Empty file.");
        string[] required = ["externalRef", "bookingDate", "amount", "currency", "counterpartyName", "remittance"];
        var idx = required.ToDictionary(c => c, c => header.FindIndex(h => h.Trim() == c));
        if (idx.Values.Any(i => i < 0)) throw new DomainException("CSV_COLUMN_NOT_FOUND", "Missing required columns for " + FormatId + ".");
        var txs = new List<BankTransaction>();
        var issues = new List<ValidationIssue>();
        List<string>? row;
        var rowNo = 0;
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        while ((row = r.ReadRecord()) is not null)
        {
            rowNo++;
            if (row.Count == 1 && row[0].Length == 0) continue;
            string Get(string c) => idx[c] < row.Count ? row[idx[c]] : "";
            var ext = Get("externalRef").Trim();
            if (ext.Length == 0 || ext.Length > BankTransactionLimits.MaxReference) { issues.Add(new ValidationIssue("BANK_REF_INVALID", $"row {rowNo}", "Missing or too long externalRef.")); continue; }
            if (!DateOnly.TryParseExact(Get("bookingDate").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) { issues.Add(new ValidationIssue("BANK_DATE_INVALID", $"row {rowNo}", "Invalid date.")); continue; }
            if (!DecimalText.TryParseWithSeparator(Get("amount"), decimalSeparator, out var amt)) { issues.Add(new ValidationIssue("BANK_AMOUNT_INVALID", $"row {rowNo}", "Invalid amount.")); continue; }
            if (StoredAmount.Problem(amt) is { } amountProblem) { issues.Add(new ValidationIssue("BANK_AMOUNT_" + amountProblem, $"row {rowNo}", "Amount cannot be stored exactly as numeric(18,2).")); continue; }
            if (!CurrencyCode.TryParse(Get("currency"), out var ccy)) { issues.Add(new ValidationIssue("BANK_CURRENCY_INVALID", $"row {rowNo}", "Invalid currency.")); continue; }
            // Duplicate check last: a rejected row never reserves its reference.
            if (!accepted.Add(ext)) { issues.Add(new ValidationIssue("BANK_REF_INVALID", $"row {rowNo}", "Duplicate externalRef.")); continue; }
            txs.Add(new BankTransaction(ext, d, amt, ccy, Get("counterpartyName"), null, Get("remittance"), null, false));
        }
        return new BankStatementParseResult(FormatId, [new BankStatementSection(null, txs)], issues);
    }
}
