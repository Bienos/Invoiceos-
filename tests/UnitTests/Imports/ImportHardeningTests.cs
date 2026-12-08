using System.IO.Compression;
using System.Text;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Imports;
using Xunit;

namespace InvoiceOS.UnitTests.Imports;

public class ImportHardeningTests
{
    [Fact]
    public void Xml_with_dtd_or_external_entity_is_rejected()
    {
        const string xxe = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><x>&e;</x>";
        var ex = Assert.Throws<DomainException>(() => SafeXml.Load(Encoding.UTF8.GetBytes(xxe)));
        Assert.Equal("XML_REJECTED", ex.Code);
        const string billion = "<?xml version=\"1.0\"?><!DOCTYPE l [<!ENTITY a \"aaaa\"><!ENTITY b \"&a;&a;&a;&a;\">]><l>&b;</l>";
        Assert.Throws<DomainException>(() => SafeXml.Load(Encoding.UTF8.GetBytes(billion)));
    }

    [Fact]
    public void Oversized_xml_is_rejected()
    {
        var big = "<x>" + new string('a', 2000) + "</x>";
        var ex = Assert.Throws<DomainException>(() => SafeXml.Load(Encoding.UTF8.GetBytes(big), maxCharacters: 1000));
        Assert.Equal("XML_REJECTED", ex.Code);
    }

    [Fact]
    public void Malformed_xml_message_does_not_echo_content()
    {
        var ex = Assert.Throws<DomainException>(() => SafeXml.Load(Encoding.UTF8.GetBytes("<a>SECRET-NIP-1234567890<b></a>")));
        Assert.DoesNotContain("1234567890", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Fa2_or_foreign_xml_is_unsupported_not_guessed()
    {
        var fa2 = "<Faktura xmlns=\"http://crd.gov.pl/wzor/2023/06/29/12648/\"><Naglowek><KodFormularza kodSystemowy=\"FA (2)\" wersjaSchemy=\"1-0E\">FA</KodFormularza></Naglowek></Faktura>";
        var r = Fa3Parser.Parse(Encoding.UTF8.GetBytes(fa2), null, SourceSystem.ManualXml, null);
        Assert.False(r.Supported);
    }

    private static byte[] Zip(params (string name, byte[] content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (name, content) in entries)
            {
                var e = z.CreateEntry(name, CompressionLevel.Optimal);
                using var s = e.Open();
                s.Write(content);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void Zip_bomb_is_rejected_by_ratio_and_size()
    {
        var zeros = new byte[30 * 1024 * 1024];
        var zip = Zip(("bomb.xml", zeros));
        var ex = Assert.Throws<DomainException>(() => ZipGuard.Extract(new MemoryStream(zip)).ToList());
        Assert.True(ex.Code is "ZIP_RATIO_EXCEEDED" or "ZIP_ENTRY_TOO_LARGE");
    }

    [Theory]
    [InlineData("../evil.xml")]
    [InlineData("/etc/passwd")]
    [InlineData("a\\..\\b.xml")]
    [InlineData("C:x.xml")]
    public void Zip_path_traversal_is_rejected(string name)
    {
        var zip = Zip((name, Encoding.UTF8.GetBytes("<a/>")));
        var ex = Assert.Throws<DomainException>(() => ZipGuard.Extract(new MemoryStream(zip)).ToList());
        Assert.Equal("ZIP_UNSAFE_PATH", ex.Code);
    }

    [Fact]
    public void Zip_entry_count_is_bounded()
    {
        var zip = Zip(Enumerable.Range(0, 20).Select(i => ($"f{i}.xml", new byte[] { 1 })).ToArray());
        var ex = Assert.Throws<DomainException>(() => ZipGuard.Extract(new MemoryStream(zip), new ZipLimits(MaxEntries: 10)).ToList());
        Assert.Equal("ZIP_TOO_MANY_ENTRIES", ex.Code);
    }

    [Theory]
    [InlineData("=HYPERLINK(\"http://x\")", "'=HYPERLINK(\"http://x\")")]
    [InlineData("+1+1", "'+1+1")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("Faktura 1", "Faktura 1")]
    public void Csv_formula_injection_is_neutralized_in_text_cells(string input, string expected)
    {
        Assert.Equal(expected, SafeCsvWriter.NeutralizeFormula(input));
    }

    [Fact]
    public void Csv_writer_keeps_numeric_cells_numeric()
    {
        var sw = new StringWriter();
        new SafeCsvWriter(sw).Text("=cmd").Number(-12.30m).Text("a;b").EndRow();
        Assert.Equal("'=cmd;-12.30;\"a;b\"\r\n", sw.ToString());
    }

    [Fact]
    public void Csv_reader_handles_quotes_newlines_and_limits()
    {
        var r = new CsvStreamReader(new StringReader("a;\"b;\"\"c\"\"\nd\";e\r\nx;y;z"), ';');
        Assert.Equal(["a", "b;\"c\"\nd", "e"], r.ReadRecord());
        Assert.Equal(["x", "y", "z"], r.ReadRecord());
        Assert.Null(r.ReadRecord());
        var tooLong = new CsvStreamReader(new StringReader(new string('a', 100)), ';', new CsvLimits(MaxFieldLength: 10));
        Assert.Equal("CSV_FIELD_TOO_LONG", Assert.Throws<DomainException>(() => tooLong.ReadRecord()).Code);
        var unterminated = new CsvStreamReader(new StringReader("\"abc"), ';');
        Assert.Equal("CSV_UNTERMINATED_QUOTE", Assert.Throws<DomainException>(() => unterminated.ReadRecord()).Code);
    }

    internal static (ErpManifest manifest, byte[] csv) Erp(string body, long count, string completeness = "complete", string? hashOverride = null)
    {
        var csv = Encoding.UTF8.GetBytes("id;ksef;nr;waluta;brutto;data;status\n" + body);
        var manifestJson = $$"""
        {"format":"invoiceos.erp-neutral/1","sourceSystem":"demo-erp","periodFrom":"2026-11-01","periodTo":"2026-11-30","direction":"incoming",
         "postingStates":["buffer","posted"],"completeness":"{{completeness}}","recordCount":{{count}},
         "file":{"sha256":"{{hashOverride ?? Hashing.Sha256Hex(csv)}}","encoding":"utf-8","delimiter":";","decimalSeparator":","},
         "columns":{"externalId":"id","ksefNumber":"ksef","invoiceNumber":"nr","currency":"waluta","grossTotal":"brutto","issueDate":"data","postingState":"status"},
         "valueMaps":{"postingState":{"B":"buffer","Z":"posted"} } }
        """;
        return (ErpManifest.Parse(manifestJson), csv);
    }

    [Fact]
    public void Erp_import_complete_when_hash_count_and_rows_agree()
    {
        var (m, csv) = Erp("1;KS-1;FV/1;PLN;1 234,56;2026-11-02;Z\n2;;FV/2;PLN;-12,30;2026-11-03;B\n3;;FV/3;PLN;;2026-11-03;B\n", 3);
        using var imp = new ErpNeutralImporter(m, new MemoryStream(csv));
        var rows = imp.Rows().ToList();
        var s = imp.Summary();
        Assert.Equal("COMPLETE", s.CoverageStatus);
        Assert.Equal(3, rows.Count);
        Assert.Equal(1234.56m, rows[0].Document.GrossTotal.Value);
        Assert.Equal(ErpPostingState.Posted, rows[0].Document.PostingState);
        Assert.Equal(-12.30m, rows[1].Document.GrossTotal.Value);
        Assert.Equal(FieldStatus.Missing, rows[2].Document.GrossTotal.Status); // missing stays missing, not zero
        Assert.Equal(DocumentDirection.Incoming, rows[0].Document.Direction);
    }

    [Fact]
    public void Erp_import_rejected_rows_hash_or_count_mismatch_make_coverage_incomplete()
    {
        // A duplicate is detected against accepted rows only (a rejected row never reserves its id): row 5 duplicates accepted row 4.
        var (m, csv) = Erp("1;;FV/1;PLN;abc;2026-11-02;Z\n2;;FV/2;XX1;1,00;2026-11-03;B\n3;;FV/3;PLN;1,00;2026-11-03;Q\n4;;FV/4;PLN;1,00;2026-11-03;B\n4;;dup;PLN;1,00;2026-11-03;B\n", 5);
        using var imp = new ErpNeutralImporter(m, new MemoryStream(csv));
        Assert.Equal("4", Assert.Single(imp.Rows().ToList()).ExternalId);
        var s = imp.Summary();
        Assert.Equal("INCOMPLETE", s.CoverageStatus);
        Assert.Equal(["INVALID_AMOUNT", "INVALID_CURRENCY", "UNMAPPED_VALUE", "DUPLICATE_EXTERNAL_ID"], s.Rejected.Select(r => r.Code));

        var (m2, csv2) = Erp("1;;FV/1;PLN;1,00;2026-11-02;Z\n", 1, hashOverride: new string('0', 64));
        using var imp2 = new ErpNeutralImporter(m2, new MemoryStream(csv2));
        _ = imp2.Rows().ToList();
        Assert.False(imp2.Summary().HashMatches);
        Assert.Equal("INCOMPLETE", imp2.Summary().CoverageStatus);

        var (m3, csv3) = Erp("1;;FV/1;PLN;1,00;2026-11-02;Z\n", 2);
        using var imp3 = new ErpNeutralImporter(m3, new MemoryStream(csv3));
        _ = imp3.Rows().ToList();
        Assert.False(imp3.Summary().CountMatches);
    }

    [Fact]
    public void Erp_manifest_rejects_unknown_format_and_missing_columns()
    {
        Assert.Equal("MANIFEST_UNSUPPORTED_FORMAT", Assert.Throws<DomainException>(() => ErpManifest.Parse("""{"format":"optima/xml","postingStates":["posted"]}""")).Code);
        Assert.Equal("MANIFEST_INVALID", Assert.Throws<DomainException>(() => ErpManifest.Parse("{not json")).Code);
    }

    [Fact]
    public void Erp_import_streams_100k_rows_with_bounded_memory()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 100_000; i++) sb.Append(i).Append(";KS-").Append(i).Append(";FV/").Append(i).Append(";PLN;").Append(i % 1000).Append(",50;2026-11-02;Z\n");
        var (m, csv) = Erp(sb.ToString(), 100_000);
        using var imp = new ErpNeutralImporter(m, new MemoryStream(csv));
        long n = 0;
        var before = GC.GetTotalMemory(true);
        foreach (var _ in imp.Rows()) n++;
        Assert.Equal(100_000, n);
        Assert.Equal("COMPLETE", imp.Summary().CoverageStatus);
        Assert.True(GC.GetTotalMemory(false) - before < 200L * 1024 * 1024);
    }

    [Fact]
    public void Invalid_utf8_is_rejected()
    {
        var (m, _) = Erp("", 0);
        var bad = Encoding.UTF8.GetBytes("id;ksef;nr;waluta;brutto;data;status\n1;;").Concat(new byte[] { 0xff, 0xfe, 0x0a }).ToArray();
        using var imp = new ErpNeutralImporter(m, new MemoryStream(bad));
        Assert.Equal("CSV_ENCODING_INVALID", Assert.Throws<DomainException>(() => imp.Rows().ToList()).Code);
    }
}
