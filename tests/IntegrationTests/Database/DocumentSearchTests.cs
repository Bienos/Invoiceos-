using Dapper;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Document search semantics after the RLS-indexable rewrite (migration 0017), against PostgreSQL under the application role.</summary>
public class DocumentSearchTests(PostgresFixture db)
{
    private static async Task InsertAsync(DbSession s, Guid company, string? ksef, string? number, string? issuer, string? buyer)
    {
        var snap = Guid.CreateVersion7();
        await s.ExecuteAsync("INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, coverage_status) VALUES (app.tenant_id(), @company, @snap, 'ERP', 'COMPLETE')", new { company, snap });
        await s.ExecuteAsync("""
            INSERT INTO app.documents (tenant_id, company_id, id, source, snapshot_id, original_sha256, external_id, ksef_number, invoice_number, issuer_nip, buyer_nip,
                                       direction, gross_status, schema_version, parser_version, normalized, currency)
            VALUES (app.tenant_id(), @company, gen_random_uuid(), 'ERP', @snap, sha256(convert_to(gen_random_uuid()::text, 'UTF8')), gen_random_uuid()::text,
                    @ksef, @number, @issuer, @buyer, 'INCOMING', 'MISSING', 'erp-neutral/1', 'test', '{}'::jsonb, 'PLN')
            """, new { company, snap, ksef, number, issuer, buyer });
    }

    [Fact]
    public async Task Search_is_a_literal_prefix_match_on_number_ksef_number_and_nips()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var svc = new DocumentService(null!);
        await db.App.RunAsync(ctx, async s =>
        {
            await InsertAsync(s, c, null, "FV/2026/001", "9900000001", "9900000101");
            await InsertAsync(s, c, null, "fv/2026/002", "9900000002", "9900000102");
            await InsertAsync(s, c, null, "FV_2026%003", "9900000003", "9900000103");
            await InsertAsync(s, c, "9900000004-20261101-ABCDEF-12", "KOR/1", "9900000004", "9900000104");
            await InsertAsync(s, c, null, "Faktura-ż", "9910000005", "9900000105");
        }, ct);

        async Task<string[]> FindAsync(string q) =>
            (await db.App.RunAsync(ctx, s => svc.ListAsync(s, c, new DocumentQuery(Search: q)), ct)).Items.Select(i => i.InvoiceNumber!).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["FV/2026/001", "fv/2026/002"], await FindAsync("fv/2026/"));   // case-insensitive on the invoice number
        Assert.Equal(["FV/2026/001", "fv/2026/002"], await FindAsync("FV/2026/0"));
        Assert.Equal(["FV_2026%003"], await FindAsync("FV_"));                      // _ is a character, not a wildcard
        Assert.Empty(await FindAsync("FV%"));                                       // % is a character, not a wildcard
        Assert.Equal(["FV_2026%003"], await FindAsync("fv_2026%"));
        Assert.Equal(["KOR/1"], await FindAsync("9900000004-2026"));                // KSeF number prefix
        Assert.Equal(["KOR/1"], await FindAsync("9900000004-20261101-abc"));        // KSeF number is matched upper-cased
        Assert.Equal(["Faktura-ż"], await FindAsync("99100"));                       // issuer NIP prefix
        Assert.Equal(["fv/2026/002"], await FindAsync("9900000102"));                // buyer NIP
        Assert.Equal(["Faktura-ż"], await FindAsync("FAKTURA-Ż"));                   // non-ASCII case folding
        Assert.Empty(await FindAsync("FV/2026/0010"));

        // Upper bound helper: next string after every string with the prefix; skips surrogates; none after U+10FFFF only.
        var bounds = await db.App.RunAsync(ctx, s => s.QuerySingleAsync<(string A, string B, string? C, string D)>(
            "SELECT app.prefix_upper('ab'), app.prefix_upper(E'a\\uD7FF'), app.prefix_upper(E'\\U0010FFFF'), app.prefix_upper(E'a\\U0010FFFF')"), ct);
        Assert.Equal("ac", bounds.A);
        Assert.Equal("a", bounds.B);
        Assert.Null(bounds.C);
        Assert.Equal("b", bounds.D);
    }
}
