using System.Text.Json;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Document visualization (DROP-ONE §2 "PDF visualization where correct, no invented fields"): built only from stored normalized
/// fields with their provenance status, never from guesses; invalid source text is not exposed; other tenants cannot read it.</summary>
public class DocumentVisualizationTests(PostgresFixture db)
{
    private static NormalizedDocument Doc() => new()
    {
        Source = SourceSystem.Ksef,
        SchemaVersion = "FA (3)/1-0E",
        ParserVersion = Fa3Parser.ParserVersion,
        KsefNumber = FieldValue<string>.Present("9900000001-20261201-ABCDEF-01", "metadata:ksefNumber"),
        InvoiceNumber = FieldValue<string>.Present("FV/DEMO/1", "/Faktura/Fa/P_2"),
        DocumentType = FieldValue<string>.Present("VAT", "/Faktura/Fa/RodzajFaktury"),
        IssuerNip = FieldValue<string>.Present("9900000001", "/Faktura/Podmiot1/DaneIdentyfikacyjne/NIP"),
        IssuerName = FieldValue<string>.Present("Sprzedawca DEMO", "/Faktura/Podmiot1/DaneIdentyfikacyjne/Nazwa"),
        BuyerNip = FieldValue<string>.Missing("/Faktura/Podmiot2/DaneIdentyfikacyjne/NIP"),
        BuyerName = FieldValue<string>.Present("Nabywca DEMO", "/Faktura/Podmiot2/DaneIdentyfikacyjne/Nazwa"),
        IssueDate = FieldValue<DateOnly>.Present(new DateOnly(2026, 12, 1), "/Faktura/Fa/P_1"),
        SaleDate = FieldValue<DateOnly>.Invalid("/Faktura/Fa/P_6", "SECRET-RAW-TEXT"),
        Currency = FieldValue<string>.Present("PLN", "/Faktura/Fa/KodWaluty"),
        NetTotalDerived = FieldValue<decimal>.Present(100.00m, "DERIVE-NET-SUM-v1"),
        VatTotalDerived = FieldValue<decimal>.Present(23.00m, "DERIVE-VAT-SUM-v1"),
        GrossTotal = FieldValue<decimal>.Missing("/Faktura/Fa/P_15"),
        Lines =
        [
            new DocumentLine(2, FieldValue<string>.Present("Usługa B", "p"), FieldValue<decimal>.Present(1m, "p"), FieldValue<decimal>.Present(40m, "p"),
                FieldValue<decimal>.Present(40m, "p"), FieldValue<string>.Present("23", "p"), false),
            new DocumentLine(1, FieldValue<string>.Present("Usługa A", "p"), FieldValue<decimal>.Missing("p"), FieldValue<decimal>.Missing("p"),
                FieldValue<decimal>.Present(60m, "p"), FieldValue<string>.Present("23", "p"), false),
        ],
    };

    [Fact]
    public async Task Visualization_keeps_provenance_and_never_fills_missing_values()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var id = Guid.CreateVersion7();
        var json = JsonSerializer.Serialize(Doc(), DocumentWriter.Json);
        await db.App.RunAsync(ctx, async s =>
        {
            var snap = Guid.CreateVersion7();
            await s.ExecuteAsync("INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, coverage_status) VALUES (app.tenant_id(), @c, @snap, 'KSEF', 'COMPLETE')", new { c, snap });
            await s.ExecuteAsync("""
                INSERT INTO app.documents (tenant_id, company_id, id, source, snapshot_id, original_sha256, external_id, ksef_number, invoice_number, issuer_nip,
                                           direction, gross_status, schema_version, parser_version, normalized, currency)
                VALUES (app.tenant_id(), @c, @id, 'KSEF', @snap, sha256('x'::bytea), @ext, '9900000001-20261201-ABCDEF-01', 'FV/DEMO/1', '9900000001',
                        'INCOMING', 'MISSING', 'FA (3)/1-0E', @pv, @json::jsonb, 'PLN')
                """, new { c, id, snap, ext = id.ToString(), pv = Fa3Parser.ParserVersion, json });
        }, ct);

        var svc = new DocumentService(null!);
        var v = await db.App.RunAsync(ctx, s => svc.VisualizationAsync(s, c, id), ct);
        Assert.Equal(("FV/DEMO/1", "PRESENT"), (v.InvoiceNumber.Value, v.InvoiceNumber.Status));
        Assert.Equal(("2026-12-01", "PRESENT"), (v.IssueDate.Value, v.IssueDate.Status));
        Assert.Equal((null, "MISSING"), (v.GrossTotal.Value, v.GrossTotal.Status));          // unknown != zero
        Assert.Equal((null, "MISSING"), (v.BuyerNip.Value, v.BuyerNip.Status));
        Assert.Equal((null, "INVALID"), (v.SaleDate.Value, v.SaleDate.Status));              // raw text never exposed
        Assert.DoesNotContain("SECRET-RAW-TEXT", JsonSerializer.Serialize(v), StringComparison.Ordinal);
        Assert.Equal(("100.00", "DERIVED"), (v.NetTotal.Value, v.NetTotal.Status));
        Assert.Equal(("23.00", "DERIVED"), (v.VatTotal.Value, v.VatTotal.Status));
        Assert.Equal([1, 2], v.Lines.Select(l => l.LineNo));
        Assert.Equal("MISSING", v.Lines[0].Quantity.Status);
        Assert.Equal("40", v.Lines[1].UnitNetPrice.Value);
        Assert.Equal("INCOMING", v.Direction);

        // Another office cannot read it (RLS: not found, not forbidden-with-data).
        var u2 = await db.NewUserAsync();
        var t2 = await db.NewOfficeAsync(u2);
        var c2 = await db.NewCompanyAsync(t2, u2);
        var ex = await Assert.ThrowsAsync<AppException>(() => db.App.RunAsync(PostgresFixture.OwnerContext(t2, u2, c2), s => svc.VisualizationAsync(s, c, id), ct));
        Assert.Contains(ex.Kind, new[] { AppErrorKind.Forbidden, AppErrorKind.NotFoundOrForbidden });
        var ex2 = await Assert.ThrowsAsync<AppException>(() => db.App.RunAsync(PostgresFixture.OwnerContext(t2, u2, c2), s => svc.VisualizationAsync(s, c2, id), ct));
        Assert.Equal(AppErrorKind.NotFoundOrForbidden, ex2.Kind);
    }
}
