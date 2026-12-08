using System.Globalization;
using System.Xml.Linq;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Imports;

namespace InvoiceOS.Domain.Bank;

public sealed record BankTransaction(
    string ExternalRef,
    DateOnly BookingDate,
    decimal Amount, // signed: credit (+), debit (−)
    CurrencyCode Currency,
    string? CounterpartyName,
    string? CounterpartyAccount,
    string? RemittanceText,
    string? EndToEndId,
    bool Reversal);

public sealed record BankStatementParseResult(string Format, string? AccountIban, IReadOnlyList<BankTransaction> Transactions, IReadOnlyList<ValidationIssue> Issues);

/// <summary>
/// ISO 20022 Bank-to-Customer Statement (camt.053) reader. Supported namespaces: camt.053.001.02 and camt.053.001.08 (public ISO
/// 20022 message definitions). Only booked entries are imported. Bank-specific MT940 dialects are not supported (fail closed).
/// The product never initiates payments.
/// </summary>
public static class Camt053Parser
{
    public static readonly string[] SupportedNamespaces =
    [
        "urn:iso:std:iso:20022:tech:xsd:camt.053.001.02",
        "urn:iso:std:iso:20022:tech:xsd:camt.053.001.08",
    ];

    public static BankStatementParseResult Parse(byte[] xml)
    {
        var doc = SafeXml.Load(xml, maxCharacters: 100L * 1024 * 1024);
        var root = doc.Root ?? throw new DomainException("BANK_FORMAT_UNSUPPORTED", "Empty document.");
        var ns = root.Name.Namespace.NamespaceName;
        if (!SupportedNamespaces.Contains(ns)) throw new DomainException("BANK_FORMAT_UNSUPPORTED", "Unsupported bank statement format or version.");
        XNamespace n = ns;
        var issues = new List<ValidationIssue>();
        var txs = new List<BankTransaction>();
        string? iban = null;
        var stmts = root.Element(n + "BkToCstmrStmt")?.Elements(n + "Stmt") ?? [];
        var entryNo = 0;
        foreach (var stmt in stmts)
        {
            iban ??= stmt.Element(n + "Acct")?.Element(n + "Id")?.Element(n + "IBAN")?.Value;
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
                var dateText = ntry.Element(n + "BookgDt")?.Element(n + "Dt")?.Value ?? ntry.Element(n + "BookgDt")?.Element(n + "DtTm")?.Value?[..10];
                if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var booking))
                {
                    issues.Add(new ValidationIssue("BANK_DATE_INVALID", path + "/BookgDt", "Booking date missing or invalid."));
                    continue;
                }
                var tx = ntry.Element(n + "NtryDtls")?.Element(n + "TxDtls");
                var credit = cdi == "CRDT";
                var party = credit
                    ? tx?.Element(n + "RltdPties")?.Element(n + "Dbtr")
                    : tx?.Element(n + "RltdPties")?.Element(n + "Cdtr");
                var partyName = party?.Element(n + "Nm")?.Value ?? party?.Element(n + "Pty")?.Element(n + "Nm")?.Value;
                var partyAcct = (credit ? tx?.Element(n + "RltdPties")?.Element(n + "DbtrAcct") : tx?.Element(n + "RltdPties")?.Element(n + "CdtrAcct"))
                    ?.Element(n + "Id")?.Element(n + "IBAN")?.Value;
                var ustrd = tx?.Element(n + "RmtInf")?.Elements(n + "Ustrd").Select(u => u.Value) ?? [];
                var remittance = string.Join(" ", ustrd);
                if (string.IsNullOrEmpty(remittance)) remittance = ntry.Element(n + "AddtlNtryInf")?.Value ?? "";
                var e2e = tx?.Element(n + "Refs")?.Element(n + "EndToEndId")?.Value;
                var reference = ntry.Element(n + "AcctSvcrRef")?.Value ?? ntry.Element(n + "NtryRef")?.Value ?? tx?.Element(n + "Refs")?.Element(n + "AcctSvcrRef")?.Value;
                if (string.IsNullOrWhiteSpace(reference))
                {
                    // No bank reference: derive a stable surrogate from entry content so re-imports deduplicate deterministically.
                    reference = "H:" + Hashing.StableKey(booking.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), amount.ToString(CultureInfo.InvariantCulture), ccy.Value, cdi, remittance, e2e, entryNo.ToString(CultureInfo.InvariantCulture))[..32];
                }
                var reversal = ntry.Element(n + "RvslInd")?.Value is "true" or "1";
                txs.Add(new BankTransaction(reference, booking, credit ? amount : -amount, ccy, partyName, partyAcct, remittance, e2e, reversal));
            }
        }
        return new BankStatementParseResult(ns.Split(':').Last(), iban, txs, issues);
    }
}

/// <summary>Neutral bank CSV ("invoiceos.bank-neutral/1"): columns externalRef;bookingDate;amount;currency;counterpartyName;remittance.</summary>
public static class BankNeutralCsvParser
{
    public const string FormatId = "invoiceos.bank-neutral/1";

    public static BankStatementParseResult Parse(Stream csv, char delimiter = ';', char decimalSeparator = ',')
    {
        using var reader = new StreamReader(csv, new System.Text.UTF8Encoding(false, true), true, 65536, leaveOpen: true);
        var r = new CsvStreamReader(reader, delimiter);
        var header = r.ReadRecord() ?? throw new DomainException("CSV_EMPTY", "Empty file.");
        string[] required = ["externalRef", "bookingDate", "amount", "currency", "counterpartyName", "remittance"];
        var idx = required.ToDictionary(c => c, c => header.FindIndex(h => h.Trim() == c));
        if (idx.Values.Any(i => i < 0)) throw new DomainException("CSV_COLUMN_NOT_FOUND", "Missing required columns for " + FormatId + ".");
        var txs = new List<BankTransaction>();
        var issues = new List<ValidationIssue>();
        List<string>? row;
        var rowNo = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while ((row = r.ReadRecord()) is not null)
        {
            rowNo++;
            if (row.Count == 1 && row[0].Length == 0) continue;
            string Get(string c) => idx[c] < row.Count ? row[idx[c]] : "";
            var ext = Get("externalRef").Trim();
            if (ext.Length == 0 || !seen.Add(ext)) { issues.Add(new ValidationIssue("BANK_REF_INVALID", $"row {rowNo}", "Missing or duplicate externalRef.")); continue; }
            if (!DateOnly.TryParseExact(Get("bookingDate").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) { issues.Add(new ValidationIssue("BANK_DATE_INVALID", $"row {rowNo}", "Invalid date.")); continue; }
            if (!DecimalText.TryParseWithSeparator(Get("amount"), decimalSeparator, out var amt)) { issues.Add(new ValidationIssue("BANK_AMOUNT_INVALID", $"row {rowNo}", "Invalid amount.")); continue; }
            if (!CurrencyCode.TryParse(Get("currency"), out var ccy)) { issues.Add(new ValidationIssue("BANK_CURRENCY_INVALID", $"row {rowNo}", "Invalid currency.")); continue; }
            txs.Add(new BankTransaction(ext, d, amt, ccy, Get("counterpartyName"), null, Get("remittance"), null, false));
        }
        return new BankStatementParseResult(FormatId, null, txs, issues);
    }
}
