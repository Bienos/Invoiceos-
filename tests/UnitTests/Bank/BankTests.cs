using System.Text;
using InvoiceOS.Domain.Bank;
using InvoiceOS.Domain.Common;
using Xunit;

namespace InvoiceOS.UnitTests.Bank;

public class BankTests
{
    private static readonly CurrencyCode Pln = CurrencyCode.Pln;

    private static BankTransaction Tx(string id, decimal amt, string text, string ccy = "PLN", int day = 1) =>
        new(id, new DateOnly(2026, 11, day), amt, CurrencyCode.Parse(ccy), "DEMO", null, text, null, false);

    [Fact]
    public void Camt053_booked_entries_are_parsed_with_sign_and_remittance()
    {
        const string xml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.02"><BkToCstmrStmt><GrpHdr><MsgId>1</MsgId></GrpHdr>
        <Stmt><Id>S1</Id><Acct><Id><IBAN>PL61109010140000071219812874</IBAN></Id></Acct>
         <Ntry><Amt Ccy="PLN">1230.00</Amt><CdtDbtInd>CRDT</CdtDbtInd><Sts>BOOK</Sts><BookgDt><Dt>2026-11-05</Dt></BookgDt><AcctSvcrRef>REF1</AcctSvcrRef>
          <NtryDtls><TxDtls><RltdPties><Dbtr><Nm>DEMO Nabywca</Nm></Dbtr></RltdPties><RmtInf><Ustrd>Zaplata FV/2026/11/0001</Ustrd></RmtInf></TxDtls></NtryDtls></Ntry>
         <Ntry><Amt Ccy="PLN">99.00</Amt><CdtDbtInd>DBIT</CdtDbtInd><Sts>BOOK</Sts><BookgDt><Dt>2026-11-06</Dt></BookgDt><AcctSvcrRef>REF2</AcctSvcrRef></Ntry>
         <Ntry><Amt Ccy="PLN">5.00</Amt><CdtDbtInd>DBIT</CdtDbtInd><Sts>PDNG</Sts><BookgDt><Dt>2026-11-06</Dt></BookgDt></Ntry>
        </Stmt></BkToCstmrStmt></Document>
        """;
        var r = Camt053Parser.Parse(Encoding.UTF8.GetBytes(xml));
        Assert.Equal(2, r.Transactions.Count);
        Assert.Equal(1230m, r.Transactions[0].Amount);
        Assert.Equal(-99m, r.Transactions[1].Amount);
        Assert.Equal("DEMO Nabywca", r.Transactions[0].CounterpartyName);
        Assert.Contains("FV/2026/11/0001", r.Transactions[0].RemittanceText, StringComparison.Ordinal);
    }

    [Fact]
    public void Unsupported_bank_format_fails_closed()
    {
        var ex = Assert.Throws<DomainException>(() => Camt053Parser.Parse(Encoding.UTF8.GetBytes("<Document xmlns=\"urn:other\"/>")));
        Assert.Equal("BANK_FORMAT_UNSUPPORTED", ex.Code);
    }

    [Fact]
    public void Partial_and_multiple_payments_accumulate()
    {
        var items = new[] { new OpenItem("i1", OpenItemKind.Receivable, "FV/1/2026", null, 1000m, Pln, 0m) };
        var r = PaymentMatcher.Match([Tx("t1", 400m, "FV/1/2026 rata 1", day: 1), Tx("t2", 600m, "FV / 1 / 2026 rata 2", day: 2)], items);
        Assert.Equal("REFERENCE_PARTIAL", r[0].ReasonCode);
        Assert.Equal("REFERENCE_FULL", r[1].ReasonCode);
        Assert.All(r, m => Assert.Equal(PaymentMatchOutcome.Proposed, m.Outcome));
    }

    [Fact]
    public void One_payment_for_several_invoices_with_exact_sum()
    {
        var items = new[]
        {
            new OpenItem("i1", OpenItemKind.Receivable, "FV/1/2026", null, 100m, Pln, 0m),
            new OpenItem("i2", OpenItemKind.Receivable, "FV/2/2026", null, 50m, Pln, 0m),
        };
        var ok = PaymentMatcher.Match([Tx("t", 150m, "FV/1/2026, FV/2/2026")], items).Single();
        Assert.Equal(PaymentMatchOutcome.Proposed, ok.Outcome);
        Assert.Equal(2, ok.Links.Count);
        var diff = PaymentMatcher.Match([Tx("t", 140m, "FV/1/2026, FV/2/2026")], items).Single();
        Assert.Equal(PaymentMatchOutcome.NeedsReview, diff.Outcome);
    }

    [Fact]
    public void Refund_currency_mismatch_and_overpayment_need_review()
    {
        var items = new[]
        {
            new OpenItem("p1", OpenItemKind.Payable, "ZAK/5", null, 200m, Pln, 0m),
            new OpenItem("r1", OpenItemKind.Receivable, "FV/9/2026", null, 100m, CurrencyCode.Parse("EUR"), 0m),
            new OpenItem("r2", OpenItemKind.Receivable, "FV/10/2026", null, 100m, Pln, 0m),
        };
        var res = PaymentMatcher.Match([Tx("a", 50m, "zwrot ZAK/5"), Tx("b", 100m, "FV/9/2026"), Tx("c", 150m, "FV/10/2026")], items);
        Assert.Equal("REFUND_REFERENCED", res.Single(x => x.TransactionRef == "a").ReasonCode);
        Assert.Equal("CURRENCY_MISMATCH", res.Single(x => x.TransactionRef == "b").ReasonCode);
        Assert.Equal("REFERENCE_OVERPAYMENT", res.Single(x => x.TransactionRef == "c").ReasonCode);
        Assert.All(res, m => Assert.Equal(PaymentMatchOutcome.NeedsReview, m.Outcome));
    }

    [Fact]
    public void Amount_only_is_never_a_proposal_and_ambiguity_is_flagged()
    {
        var items = new[]
        {
            new OpenItem("i1", OpenItemKind.Receivable, "FV/1/2026", null, 100m, Pln, 0m),
            new OpenItem("i2", OpenItemKind.Receivable, "FV/2/2026", null, 100m, Pln, 0m),
            new OpenItem("i3", OpenItemKind.Receivable, "FV/3/2026", null, 77m, Pln, 0m),
        };
        var r = PaymentMatcher.Match([Tx("a", 100m, "przelew"), Tx("b", 77m, "przelew")], items);
        Assert.Equal("AMBIGUOUS_AMOUNT_CANDIDATES", r[0].ReasonCode);
        Assert.Equal("AMOUNT_ONLY_SINGLE_CANDIDATE", r[1].ReasonCode);
        Assert.All(r, m => Assert.NotEqual(PaymentMatchOutcome.Proposed, m.Outcome));
    }

    [Fact]
    public void Invoice_number_token_boundaries_are_respected()
    {
        var items = new[] { new OpenItem("i1", OpenItemKind.Receivable, "FV/1", null, 10m, Pln, 0m) };
        var r = PaymentMatcher.Match([Tx("a", 10m, "zaplata FV/10")], items).Single();
        Assert.NotEqual("REFERENCE_FULL", r.ReasonCode);
    }
}
