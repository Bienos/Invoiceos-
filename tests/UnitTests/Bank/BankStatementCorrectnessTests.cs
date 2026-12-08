using System.Text;
using InvoiceOS.Domain.Bank;
using InvoiceOS.Domain.Common;
using Xunit;

namespace InvoiceOS.UnitTests.Bank;

/// <summary>Regression tests for verified defects in the bank statement parsers. Synthetic data only.</summary>
public class BankStatementCorrectnessTests
{
    private const string CsvHeader = "externalRef;bookingDate;amount;currency;counterpartyName;remittance\n";

    private static string Camt(params string[] statements) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Document xmlns=\"urn:iso:std:iso:20022:tech:xsd:camt.053.001.08\"><BkToCstmrStmt>" +
        "<GrpHdr><MsgId>DEMO</MsgId></GrpHdr>" + string.Concat(statements) + "</BkToCstmrStmt></Document>";

    private static string Stmt(string iban, params string[] entries) =>
        $"<Stmt><Id>S-{iban[^4..]}</Id><Acct><Id><IBAN>{iban}</IBAN></Id></Acct>{string.Concat(entries)}</Stmt>";

    private static string Entry(string amount, string cdi, string bookingDate, string? reference = null, string details = "", string dateElement = "Dt") =>
        $"<Ntry>{(reference is null ? "" : $"<NtryRef>{reference}</NtryRef>")}<Amt Ccy=\"PLN\">{amount}</Amt><CdtDbtInd>{cdi}</CdtDbtInd><Sts><Cd>BOOK</Cd></Sts>" +
        $"<BookgDt><{dateElement}>{bookingDate}</{dateElement}></BookgDt>{details}</Ntry>";

    private static string TxDtls(string? endToEnd, params string[] ustrd) =>
        "<TxDtls>" + (endToEnd is null ? "" : $"<Refs><EndToEndId>{endToEnd}</EndToEndId></Refs>") +
        "<RmtInf>" + string.Concat(ustrd.Select(u => $"<Ustrd>{u}</Ustrd>")) + "</RmtInf></TxDtls>";

    private static BankStatementParseResult ParseCamt(string xml) => Camt053Parser.Parse(Encoding.UTF8.GetBytes(xml));

    // ---- 12. bank CSV with invalid or non-UTF-8 encoding is a validated error ----

    [Fact]
    public void Bank_csv_with_invalid_utf8_is_a_validated_error()
    {
        var bytes = Encoding.UTF8.GetBytes(CsvHeader + "T1;2026-11-04;1,00;PLN;DEMO;").Concat(new byte[] { 0xFF, 0x0A }).ToArray();
        var ex = Assert.Throws<DomainException>(() => BankNeutralCsvParser.Parse(new MemoryStream(bytes)));
        Assert.Equal("CSV_ENCODING_INVALID", ex.Code);
    }

    [Fact]
    public void Bank_csv_in_utf16_is_rejected()
    {
        var enc = new UnicodeEncoding(false, true);
        var bytes = enc.GetPreamble().Concat(enc.GetBytes(CsvHeader + "T1;2026-11-04;1,00;PLN;DEMO;x\n")).ToArray();
        Assert.Equal("CSV_ENCODING_INVALID", Assert.Throws<DomainException>(() => BankNeutralCsvParser.Parse(new MemoryStream(bytes))).Code);
    }

    // ---- 13. a short or malformed DtTm is a validated issue ----

    [Theory]
    [InlineData("2026-11")]
    [InlineData("")]
    [InlineData("2026-11-06garbage")]
    [InlineData("2026-11-06T25:00:00")]
    public void Camt_invalid_booking_date_time_is_an_issue_not_a_crash(string dtTm)
    {
        var r = ParseCamt(Camt(Stmt("PL00000000000000000000000001", Entry("10.00", "CRDT", dtTm, "R1", dateElement: "DtTm"))));
        Assert.Empty(r.Transactions);
        Assert.Equal("BANK_DATE_INVALID", Assert.Single(r.Issues).Code);
    }

    [Fact]
    public void Camt_booking_date_time_keeps_the_stated_local_date()
    {
        var r = ParseCamt(Camt(Stmt("PL00000000000000000000000001", Entry("10.00", "CRDT", "2026-11-06T23:30:00+01:00", "R1", dateElement: "DtTm"))));
        Assert.Equal(new DateOnly(2026, 11, 6), Assert.Single(r.Transactions).BookingDate);
    }

    // ---- 15. batch-booked entries: one transaction per Ntry, remittance from every TxDtls ----

    [Fact]
    public void Camt_batch_entry_is_one_transaction_with_remittance_from_all_details()
    {
        var details = "<NtryDtls>" + TxDtls("E2E-1", "FV/A/1") + TxDtls("E2E-2", "FV/A/2", "rata") + "</NtryDtls><NtryDtls>" + TxDtls(null, "FV/A/3") + "</NtryDtls>";
        var r = ParseCamt(Camt(Stmt("PL00000000000000000000000001", Entry("300.00", "DBIT", "2026-11-06", "BATCH-1", details))));
        var tx = Assert.Single(r.Transactions);
        Assert.Equal(-300.00m, tx.Amount);
        Assert.Equal("FV/A/1 FV/A/2 rata FV/A/3", tx.RemittanceText);
    }

    // ---- 17. the surrogate reference does not depend on the entry's position in the file ----

    [Fact]
    public void Camt_surrogate_reference_is_content_based_not_positional()
    {
        const string iban = "PL00000000000000000000000001";
        var a = Entry("10.00", "DBIT", "2026-11-06", details: "<NtryDtls>" + TxDtls(null, "Oplata A") + "</NtryDtls>");
        var b = Entry("20.00", "DBIT", "2026-11-06", details: "<NtryDtls>" + TxDtls(null, "Oplata B") + "</NtryDtls>");
        var first = ParseCamt(Camt(Stmt(iban, a, b)));
        var second = ParseCamt(Camt(Stmt(iban, b, a)));
        Assert.Equal(first.Transactions.Single(t => t.Amount == -10m).ExternalRef, second.Transactions.Single(t => t.Amount == -10m).ExternalRef);
        Assert.Equal(first.Transactions.Single(t => t.Amount == -20m).ExternalRef, second.Transactions.Single(t => t.Amount == -20m).ExternalRef);
        Assert.StartsWith("H2:", first.Transactions[0].ExternalRef, StringComparison.Ordinal);

        // The same entry on another account is a different transaction.
        var other = ParseCamt(Camt(Stmt("PL00000000000000000000000002", a)));
        Assert.NotEqual(first.Transactions.Single(t => t.Amount == -10m).ExternalRef, Assert.Single(other.Transactions).ExternalRef);

        // Two identical entries in one statement stay two transactions (occurrence number), and keep their keys when another entry is inserted before them.
        var twice = ParseCamt(Camt(Stmt(iban, a, a)));
        Assert.Equal(2, twice.Transactions.Select(t => t.ExternalRef).Distinct().Count());
        var shifted = ParseCamt(Camt(Stmt(iban, b, a, a)));
        Assert.Equal(twice.Transactions.Select(t => t.ExternalRef), shifted.Transactions.Where(t => t.Amount == -10m).Select(t => t.ExternalRef));
    }

    // ---- 11. bank amounts that do not fit numeric(18,2) exactly are rejected, never rounded ----

    [Fact]
    public void Bank_csv_amount_scale_and_range_are_checked()
    {
        var csv = CsvHeader + "T1;2026-11-04;1,005;PLN;DEMO;x\nT2;2026-11-04;10000000000000000;PLN;DEMO;x\nT3;2026-11-04;1,50;PLN;DEMO;x\nT4;2026-11-04;2,000;PLN;DEMO;x\n";
        var r = BankNeutralCsvParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        Assert.Equal(["BANK_AMOUNT_SCALE_EXCEEDED", "BANK_AMOUNT_OUT_OF_RANGE"], r.Issues.Select(i => i.Code));
        Assert.Equal([1.50m, 2m], r.Transactions.Select(t => t.Amount));
    }

    [Fact]
    public void Camt_amount_scale_is_checked()
    {
        var r = ParseCamt(Camt(Stmt("PL00000000000000000000000001", Entry("10.005", "CRDT", "2026-11-06", "R1"), Entry("10.50", "CRDT", "2026-11-06", "R2"))));
        Assert.Equal("BANK_AMOUNT_SCALE_EXCEEDED", Assert.Single(r.Issues).Code);
        Assert.Equal(10.50m, Assert.Single(r.Transactions).Amount);
    }
}
