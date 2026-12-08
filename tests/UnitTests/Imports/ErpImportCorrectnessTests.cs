using System.Text;
using System.Text.Json.Nodes;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Domain.Imports;
using Xunit;

namespace InvoiceOS.UnitTests.Imports;

/// <summary>Regression tests for verified defects in the neutral ERP import and the shared CSV reader. Synthetic data only.</summary>
public class ErpImportCorrectnessTests
{
    private const string Header = "id;nr;waluta;brutto;data;status;kier;poza;netto;vat";

    private static byte[] Csv(string body) => Encoding.UTF8.GetBytes(Header + "\n" + body);

    private static JsonObject Manifest(byte[] csv, long count) => new()
    {
        ["format"] = "invoiceos.erp-neutral/1",
        ["sourceSystem"] = "demo-erp",
        ["periodFrom"] = "2026-11-01",
        ["periodTo"] = "2026-11-30",
        ["direction"] = "both",
        ["postingStates"] = new JsonArray("buffer", "posted"),
        ["completeness"] = "complete",
        ["recordCount"] = count,
        ["file"] = new JsonObject { ["sha256"] = Hashing.Sha256Hex(csv), ["encoding"] = "utf-8", ["delimiter"] = ";", ["decimalSeparator"] = "," },
        ["columns"] = new JsonObject
        {
            ["externalId"] = "id", ["invoiceNumber"] = "nr", ["currency"] = "waluta", ["grossTotal"] = "brutto", ["issueDate"] = "data",
            ["postingState"] = "status", ["direction"] = "kier", ["outOfKsefScope"] = "poza", ["netTotal"] = "netto", ["vatTotal"] = "vat",
        },
        ["valueMaps"] = new JsonObject { ["postingState"] = new JsonObject { ["B"] = "buffer", ["Z"] = "posted" } },
    };

    private static (List<ErpParsedRow> Rows, ErpImportSummary Summary) Run(JsonObject manifest, byte[] csv)
    {
        var m = ErpManifest.Parse(manifest.ToJsonString());
        using var imp = new ErpNeutralImporter(m, new MemoryStream(csv));
        var rows = imp.Rows().ToList();
        return (rows, imp.Summary());
    }

    // ---- 1. null values in the manifest are validated errors, never NullReferenceException ----

    [Theory]
    [InlineData("file")]
    [InlineData("columns")]
    [InlineData("postingStates")]
    [InlineData("valueMaps")]
    [InlineData("sourceSystem")]
    [InlineData("periodFrom")]
    [InlineData("file.sha256")]
    [InlineData("file.delimiter")]
    [InlineData("columns.externalId")]
    [InlineData("valueMaps.postingState")]
    [InlineData("valueMaps.postingState.B")]
    [InlineData("postingStates[0]")]
    public void Manifest_null_values_are_rejected_as_manifest_errors(string path)
    {
        var csv = Csv("1;FV/1;PLN;1,00;2026-11-02;Z;;;;\n");
        var manifest = Manifest(csv, 1);
        SetNull(manifest, path);
        var ex = Assert.Throws<DomainException>(() => ErpManifest.Parse(manifest.ToJsonString()));
        Assert.Equal("MANIFEST_INVALID", ex.Code);
    }

    private static void SetNull(JsonObject root, string path)
    {
        if (path.EndsWith("[0]", StringComparison.Ordinal)) { root[path[..^3]]!.AsArray()[0] = null; return; }
        var parts = path.Split('.');
        JsonObject node = root;
        foreach (var p in parts[..^1]) node = node[p]!.AsObject();
        node[parts[^1]] = null;
    }

    // ---- 2. a UTF-8 byte-order mark before the manifest JSON is accepted ----

    [Fact]
    public void Manifest_with_utf8_bom_is_accepted()
    {
        var csv = Csv("1;FV/1;PLN;1,00;2026-11-02;Z;;;;\n");
        var m = ErpManifest.Parse("﻿" + Manifest(csv, 1).ToJsonString());
        Assert.Equal(ErpManifest.FormatId, m.Format);
    }

    // ---- 3. CSV column limit is exact ----

    [Fact]
    public void Csv_column_limit_is_exact()
    {
        var limits = new CsvLimits(MaxColumns: 200);
        var exactly200 = string.Join(';', Enumerable.Range(0, 200).Select(i => "c" + i));
        var r = new CsvStreamReader(new StringReader(exactly200 + "\n" + exactly200), ';', limits);
        Assert.Equal(200, r.ReadRecord()!.Count);
        Assert.Equal(200, r.ReadRecord()!.Count); // last record without a line break
        var too = string.Join(';', Enumerable.Range(0, 201).Select(i => "c" + i));
        Assert.Equal("CSV_TOO_MANY_COLUMNS", Assert.Throws<DomainException>(() => new CsvStreamReader(new StringReader(too + "\n"), ';', limits).ReadRecord()).Code);
        Assert.Equal("CSV_TOO_MANY_COLUMNS", Assert.Throws<DomainException>(() => new CsvStreamReader(new StringReader(too), ';', limits).ReadRecord()).Code);
        Assert.Equal("CSV_TOO_MANY_COLUMNS", Assert.Throws<DomainException>(() => new CsvStreamReader(new StringReader("a;b;c;d"), ';', new CsvLimits(MaxColumns: 3)).ReadRecord()).Code);
        Assert.Equal(3, new CsvStreamReader(new StringReader("a;b;c"), ';', new CsvLimits(MaxColumns: 3)).ReadRecord()!.Count);
    }

    // ---- 4. only UTF-8 is accepted ----

    public static TheoryData<string> NonUtf8Encodings => ["utf-16le", "utf-16be", "utf-32le", "utf-32be"];

    private static Encoding ByName(string name) => name switch
    {
        "utf-16le" => new UnicodeEncoding(false, true),
        "utf-16be" => new UnicodeEncoding(true, true),
        "utf-32le" => new UTF32Encoding(false, true),
        _ => new UTF32Encoding(true, true),
    };

    [Theory]
    [MemberData(nameof(NonUtf8Encodings))]
    public void Utf16_and_utf32_files_with_bom_are_rejected(string encoding)
    {
        var enc = ByName(encoding);
        var text = Header + "\n1;FV/1;PLN;1,00;2026-11-02;Z;;;;\n";
        var bytes = enc.GetPreamble().Concat(enc.GetBytes(text)).ToArray();
        var m = ErpManifest.Parse(Manifest(bytes, 1).ToJsonString());
        using var imp = new ErpNeutralImporter(m, new MemoryStream(bytes));
        Assert.Equal("CSV_ENCODING_INVALID", Assert.Throws<DomainException>(() => imp.Rows().ToList()).Code);
    }

    [Fact]
    public void Utf16_file_without_bom_is_rejected_as_encoding_error()
    {
        var bytes = Encoding.Unicode.GetBytes(Header + "\n1;FV/1;PLN;1,00;2026-11-02;Z;;;;\n");
        var m = ErpManifest.Parse(Manifest(bytes, 1).ToJsonString());
        using var imp = new ErpNeutralImporter(m, new MemoryStream(bytes));
        Assert.Equal("CSV_ENCODING_INVALID", Assert.Throws<DomainException>(() => imp.Rows().ToList()).Code);
    }

    [Fact]
    public void Utf8_csv_with_bom_is_accepted_and_hashed_over_raw_bytes()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Csv("1;FV/1;PLN;1,00;2026-11-02;Z;;;;\n")).ToArray();
        var (rows, s) = Run(Manifest(bytes, 1), bytes);
        Assert.Single(rows);
        Assert.True(s.HashMatches);
        Assert.Equal("COMPLETE", s.CoverageStatus);
    }

    [Fact]
    public void Invalid_utf8_at_the_end_of_the_file_is_rejected()
    {
        var bytes = Csv("1;FV/1;PLN;1,00;2026-11-02;Z;;;;\n2;FV/2;PLN;1,00;2026-11-02;Z;;;;").Concat(new byte[] { 0xC5 }).ToArray();
        var m = ErpManifest.Parse(Manifest(bytes, 2).ToJsonString());
        using var imp = new ErpNeutralImporter(m, new MemoryStream(bytes));
        Assert.Equal("CSV_ENCODING_INVALID", Assert.Throws<DomainException>(() => imp.Rows().ToList()).Code);
    }

    // ---- 5. an unmapped outOfKsefScope value is rejected, not read as false ----

    [Fact]
    public void Unmapped_out_of_ksef_scope_value_is_rejected()
    {
        var csv = Csv("1;FV/1;PLN;1,00;2026-11-02;Z;;maybe;;\n2;FV/2;PLN;1,00;2026-11-02;Z;;tak;;\n3;FV/3;PLN;1,00;2026-11-02;Z;;yes;;\n4;FV/4;PLN;1,00;2026-11-02;Z;;0;;\n5;FV/5;PLN;1,00;2026-11-02;Z;;;;\n");
        var (rows, s) = Run(Manifest(csv, 5), csv);
        Assert.Equal([new ErpRowError(1, "UNMAPPED_VALUE", "outOfKsefScope"), new ErpRowError(2, "UNMAPPED_VALUE", "outOfKsefScope")], s.Rejected);
        Assert.Equal(["3", "4", "5"], rows.Select(r => r.ExternalId));
        Assert.True(rows[0].Document.OutOfKsefScope);
        Assert.False(rows[1].Document.OutOfKsefScope);
        Assert.False(rows[2].Document.OutOfKsefScope); // empty cell: documented manifest fallback

        var mapped = Manifest(csv, 2);
        mapped["valueMaps"]!["outOfKsefScope"] = new JsonObject { ["T"] = "true", ["N"] = "false" };
        var csv2 = Csv("1;FV/1;PLN;1,00;2026-11-02;Z;;T;;\n2;FV/2;PLN;1,00;2026-11-02;Z;;X;;\n");
        mapped["file"]!["sha256"] = Hashing.Sha256Hex(csv2);
        var (rows2, s2) = Run(mapped, csv2);
        Assert.Equal([new ErpRowError(2, "UNMAPPED_VALUE", "outOfKsefScope")], s2.Rejected);
        Assert.True(Assert.Single(rows2).Document.OutOfKsefScope);
    }

    // ---- 6. rows outside the declared period, direction or posting states are rejected ----

    [Fact]
    public void Rows_outside_the_declared_scope_are_rejected()
    {
        var csv = Csv(
            "1;FV/1;PLN;1,00;2026-11-02;Z;incoming;;;\n" +   // accepted
            "2;FV/2;PLN;1,00;2026-10-31;Z;incoming;;;\n" +   // before period
            "3;FV/3;PLN;1,00;2026-12-01;Z;incoming;;;\n" +   // after period
            "4;FV/4;PLN;1,00;2026-11-03;Z;outgoing;;;\n" +   // direction not declared
            "5;FV/5;PLN;1,00;2026-11-03;B;incoming;;;\n" +   // posting state not declared
            "6;FV/6;PLN;1,00;;Z;;;;\n");                     // no issue date (period not verifiable), manifest direction applies
        var manifest = Manifest(csv, 6);
        manifest["direction"] = "incoming";
        manifest["postingStates"] = new JsonArray("posted");
        var (rows, s) = Run(manifest, csv);
        Assert.Equal(
            [new ErpRowError(2, "OUTSIDE_DECLARED_PERIOD", "issueDate"), new ErpRowError(3, "OUTSIDE_DECLARED_PERIOD", "issueDate"),
             new ErpRowError(4, "DIRECTION_NOT_DECLARED", "direction"), new ErpRowError(5, "POSTING_STATE_NOT_DECLARED", "postingState")],
            s.Rejected);
        Assert.Equal(["1", "6"], rows.Select(r => r.ExternalId));
        Assert.Equal(DocumentDirection.Incoming, rows[1].Document.Direction);
        Assert.Equal(ErpPostingState.Posted, rows[1].Document.PostingState);
        Assert.Equal("INCOMPLETE", s.CoverageStatus);
    }

    // ---- 7. the manifest period is required ----

    [Theory]
    [InlineData("periodFrom")]
    [InlineData("periodTo")]
    public void Manifest_period_is_required(string field)
    {
        var csv = Csv("");
        var manifest = Manifest(csv, 0);
        manifest.Remove(field);
        Assert.Equal("MANIFEST_INVALID", Assert.Throws<DomainException>(() => ErpManifest.Parse(manifest.ToJsonString())).Code);
    }

    // ---- 8. duplicate detection runs after row validation ----

    [Fact]
    public void Invalid_row_does_not_reserve_its_external_id()
    {
        var csv = Csv(
            "X;FV/1;P1N;1,00;2026-11-02;Z;;;;\n" +    // invalid currency: rejected, id not registered
            "X;FV/1;PLN;1,00;2026-11-02;Z;;;;\n" +    // first valid occurrence: accepted
            "X;FV/1;PLN;2,00;2026-11-02;Z;;;;\n" +    // later valid occurrence: duplicate
            "X;FV/1;PLN;abc;2026-11-02;Z;;;;\n");     // invalid row with a known id: reported by its own validation failure
        var (rows, s) = Run(Manifest(csv, 4), csv);
        var accepted = Assert.Single(rows);
        Assert.Equal(2, accepted.RowNumber);
        Assert.Equal(
            [new ErpRowError(1, "INVALID_CURRENCY", "currency"), new ErpRowError(3, "DUPLICATE_EXTERNAL_ID", "externalId"), new ErpRowError(4, "INVALID_AMOUNT", "grossTotal")],
            s.Rejected);
    }

    // ---- 11. amounts that do not fit numeric(18,2) exactly are rejected, never rounded ----

    [Fact]
    public void Amounts_beyond_two_decimals_or_out_of_range_are_rejected()
    {
        var csv = Csv(
            "1;FV/1;PLN;1,005;2026-11-02;Z;;;;\n" +
            "2;FV/2;PLN;1,00;2026-11-02;Z;;;0,001;\n" +
            "3;FV/3;PLN;1,00;2026-11-02;Z;;;;0,231\n" +
            "4;FV/4;PLN;10000000000000000,00;2026-11-02;Z;;;;\n" +
            "5;FV/5;PLN;1,500;2026-11-02;Z;;;1,2;0,30\n" +   // trailing zero: exactly representable, accepted
            "6;FV/6;PLN;-9999999999999999,99;2026-11-02;Z;;;;\n");
        var (rows, s) = Run(Manifest(csv, 6), csv);
        Assert.Equal(
            [new ErpRowError(1, "AMOUNT_SCALE_EXCEEDED", "grossTotal"), new ErpRowError(2, "AMOUNT_SCALE_EXCEEDED", "netTotal"),
             new ErpRowError(3, "AMOUNT_SCALE_EXCEEDED", "vatTotal"), new ErpRowError(4, "AMOUNT_OUT_OF_RANGE", "grossTotal")],
            s.Rejected);
        Assert.Equal(["5", "6"], rows.Select(r => r.ExternalId));
        Assert.Equal(1.5m, rows[0].Document.GrossTotal.Value);
        Assert.Equal(-9999999999999999.99m, rows[1].Document.GrossTotal.Value);
    }
}
