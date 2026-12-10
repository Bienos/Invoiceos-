using System.Security.Cryptography;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Billing;
using InvoiceOS.Domain.Common;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.Infrastructure.Gateways;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.IntegrationTests.Support;
using InvoiceOS.KsefContracts;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>A KSeF export whose second part fails after the first part was persisted: the retried job continues the same snapshot
/// (recorded on the export run) and does not store the first part's XML again.</summary>
public class KsefSyncRetryTests(PostgresFixture db)
{
    private sealed class TwoPartExport(IReadOnlyList<ExportedInvoice> invoices) : IKsefReadGatewayClient
    {
        public int Part1Calls;
        public bool Configured => true;
        public Task<StartExportResponse> StartExportAsync(StartExportRequest request, CancellationToken ct) => Task.FromResult(new StartExportResponse("SYNTH-REF-1"));
        public Task<ExportStatusResponse> ExportStatusAsync(ExportStatusRequest request, CancellationToken ct) =>
            Task.FromResult(new ExportStatusResponse("READY", 200, null, false, invoices[^1].PermanentStorageDate, invoices[^1].PermanentStorageDate, invoices.Count, 2));
        public Task<ExportPartResponse> ExportPartAsync(ExportPartRequest request, CancellationToken ct)
        {
            if (request.PartIndex == 1 && Interlocked.Increment(ref Part1Calls) == 1) throw new HttpRequestException("synthetic transient failure of part 1");
            var inv = invoices[request.PartIndex];
            return Task.FromResult(new ExportPartResponse(request.PartIndex, [inv], [inv.KsefNumber], []));
        }
    }

    private static ExportedInvoice Invoice(string sellerNip, int n, DateTimeOffset stored)
    {
        var draft = new InvoiceDraft
        {
            Kind = InvoiceKind.Vat,
            Number = $"FV/SYNC/{n}",
            IssueDate = new DateOnly(2026, 12, 1),
            SaleDate = new DateOnly(2026, 12, 1),
            Currency = CurrencyCode.Pln,
            Seller = new Party(sellerNip, "DEMO Sprzedawca", "PL", "ul. Syntetyczna 1, 00-001 Warszawa", null),
            Buyer = new Party(Nip.Synthetic(900 + n), "DEMO Nabywca", "PL", "ul. Testowa 2, 30-001 Kraków", null),
            Lines = [new InvoiceLineInput("Usługa DEMO", "szt.", 1m, 100m * n, "23")],
        };
        var xml = Fa3Builder.Build(draft, stored).Xml;
        return new ExportedInvoice($"{sellerNip}-20261201-SYNTH{n:D6}-00", Convert.ToBase64String(xml), Convert.ToHexStringLower(SHA256.HashData(xml)), stored, null);
    }

    [Fact]
    public async Task Retry_after_a_failed_second_part_continues_the_same_snapshot_without_duplicating_originals()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var nip = await db.AdminScalarAsync<string>("SELECT nip FROM app.companies WHERE id = @c", new { c });
        var connections = new ConnectionService(null!, TimeProvider.System); // DEMO connections never reach a gateway at creation
        var conn = await db.App.RunAsync(PostgresFixture.OwnerContext(t, u, c),
            s => connections.CreateAsync(s, c, new CreateConnectionRequest("KSEF_READ", "DEMO", "Synteza", null)), ct);

        var epoch = await db.AdminScalarAsync<int>("SELECT revocation_epoch FROM app.connections WHERE id = @conn", new { conn });
        // A leased job, as the job runner would hold it (RUNNING, future lease, fencing token 1).
        var jobId = Guid.CreateVersion7();
        await db.AdminExecAsync("""
            INSERT INTO app.jobs (id, tenant_id, company_id, kind, payload, idempotency_key, status, lease_owner, lease_expires_at, fencing_token, connection_id, connection_epoch, started_at)
            VALUES (@jobId, @t, @c, 'ksef.sync', jsonb_build_object('connectionId', @conn, 'subjectType', 'Subject1'), @key, 'RUNNING', 'test', now() + interval '10 minutes', 1, @conn, @epoch, now())
            """, new { jobId, t, c, conn, epoch, key = $"sync-retry-test:{jobId:N}" });
        var job = new ClaimedJob
        {
            Id = jobId, TenantId = t, CompanyId = c, Kind = "ksef.sync", Payload = $$"""{"connectionId":"{{conn}}","subjectType":"Subject1"}""",
            FencingToken = 1, ConnectionId = conn, ConnectionEpoch = epoch, RequestedBy = u,
        };
        var stored = new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero);
        var gateway = new TwoPartExport([Invoice(nip, 1, stored), Invoice(nip, 2, stored.AddMinutes(5))]);
        var processor = new KsefSyncProcessor(db.Worker, gateway, new ObjectStorage(new FileSystemBlobStore(db.BlobRoot), db.Keys), TimeProvider.System);
        var ctx = AccessContext.System(t, c, ActorKind.Worker);

        await Assert.ThrowsAsync<HttpRequestException>(() => processor.RunAsync(ctx, job, ct));
        var firstSnapshot = await db.AdminScalarAsync<Guid?>("SELECT snapshot_id FROM app.ksef_export_runs WHERE company_id = @c", new { c });
        Assert.NotNull(firstSnapshot);
        Assert.Equal(1, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.documents WHERE company_id = @c", new { c }));

        var outcome = await processor.RunAsync(ctx, job, ct);
        Assert.Equal("PERSISTED", outcome.Result);

        // One snapshot holds both documents and is complete; part 0's XML was stored once.
        var snapshots = (await db.AdminQueryAsync<(Guid Id, string Coverage, long? Count)>(
            "SELECT id, coverage_status, record_count FROM app.source_snapshots WHERE company_id = @c AND source = 'KSEF'", new { c })).ToList();
        var snap = Assert.Single(snapshots);
        Assert.Equal(firstSnapshot, snap.Id);
        Assert.Equal("COMPLETE", snap.Coverage);
        Assert.Equal(2, snap.Count);
        Assert.Equal(2, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.documents WHERE company_id = @c AND snapshot_id = @id", new { c, id = snap.Id }));
        Assert.Equal(2, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.objects WHERE company_id = @c AND kind = 'KSEF_XML'", new { c }));
        Assert.Equal("PERSISTED", await db.AdminScalarAsync<string>("SELECT status FROM app.ksef_export_runs WHERE company_id = @c", new { c }));
        Assert.Equal(2, gateway.Part1Calls);
    }
}
