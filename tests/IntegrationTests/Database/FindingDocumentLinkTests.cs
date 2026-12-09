using Dapper;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>
/// Open-finding counts on documents come from app.finding_document_links, which a trigger derives from the findings' record id
/// arrays. These tests run against PostgreSQL under the application role (RLS forced).
/// </summary>
public class FindingDocumentLinkTests(PostgresFixture db)
{
    private static Task<Guid> InsertFindingAsync(DbSession s, Guid company, string key, string[] ksefIds, string[] erpIds) =>
        s.ExecuteScalarAsync<Guid>("""
            INSERT INTO app.findings (tenant_id, company_id, issue_key, code, severity, match_status, comparison_status, posting_status, coverage_status,
                                      reason_code, evidence_hash, evidence, ksef_record_ids, erp_record_ids, first_seen_run, last_seen_run)
            VALUES (app.tenant_id(), @company, @key, 'AMOUNT_MISMATCH', 'High', 'MATCHED', 'DIFFERENT', 'UNKNOWN', 'COMPLETE',
                    'TEST', 'h', '{}'::jsonb, @ksefIds, @erpIds, gen_random_uuid(), gen_random_uuid())
            RETURNING id
            """, new { company, key, ksefIds, erpIds });

    [Fact]
    public async Task Open_finding_counts_follow_record_ids_and_review_status()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var svc = new DocumentService(null!); // list/detail do not touch object storage

        var (a, b) = await db.App.RunAsync(ctx, async s =>
            (await TenantIsolationTests.InsertDocumentAsync(s, c, "KSEF-LINK-A"), await TenantIsolationTests.InsertDocumentAsync(s, c, "KSEF-LINK-B")), ct);
        var (f1, f2) = await db.App.RunAsync(ctx, async s =>
        {
            // f1 references A on both sides (counted once) and a non-uuid id (ignored); f2 references A and B.
            var f1 = await InsertFindingAsync(s, c, "issue-key-0001", [a.ToString()], [a.ToString(), "not-a-uuid"]);
            var f2 = await InsertFindingAsync(s, c, "issue-key-0002", [b.ToString()], [a.ToString()]);
            return (f1, f2);
        }, ct);

        async Task<Dictionary<Guid, int>> CountsAsync() =>
            (await db.App.RunAsync(ctx, s => svc.ListAsync(s, c, new DocumentQuery()), ct)).Items.ToDictionary(i => i.Id, i => i.OpenFindings);

        var counts = await CountsAsync();
        Assert.Equal(2, counts[a]);
        Assert.Equal(1, counts[b]);
        var detail = await db.App.RunAsync(ctx, s => svc.GetAsync(s, c, a), ct);
        Assert.Equal(new[] { f1, f2 }.Order(), detail.Findings.Select(f => f.Id).Order());
        Assert.Equal(2, detail.Summary.OpenFindings);

        // Changing record ids re-derives the links; resolving a finding removes it from the open count but keeps it related.
        await db.App.RunAsync(ctx, async s =>
        {
            await s.ExecuteAsync("UPDATE app.findings SET erp_record_ids = '{}' WHERE company_id = @c AND id = @f2", new { c, f2 });
            await s.ExecuteAsync("UPDATE app.findings SET review_status = 'RESOLVED', resolved_at = now() WHERE company_id = @c AND id = @f1", new { c, f1 });
        }, ct);
        counts = await CountsAsync();
        Assert.Equal(0, counts[a]);
        Assert.Equal(1, counts[b]);
        detail = await db.App.RunAsync(ctx, s => svc.GetAsync(s, c, a), ct);
        Assert.Equal([f1], detail.Findings.Select(f => f.Id));

        // Links are tenant-scoped like everything else: another tenant sees none.
        var u2 = await db.NewUserAsync();
        var t2 = await db.NewOfficeAsync(u2);
        var c2 = await db.NewCompanyAsync(t2, u2);
        var foreign = await db.App.RunAsync(PostgresFixture.OwnerContext(t2, u2, c2), s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.finding_document_links"), ct);
        Assert.Equal(0, foreign);
        var own = await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<long>("SELECT count(*) FROM app.finding_document_links"), ct);
        Assert.Equal(2, own); // f1->A, f2->B
    }
}
