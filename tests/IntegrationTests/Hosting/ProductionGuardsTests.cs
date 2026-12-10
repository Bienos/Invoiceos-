using System.Security.Cryptography;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure;
using InvoiceOS.Infrastructure.Features.Billing;
using InvoiceOS.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace InvoiceOS.IntegrationTests.Hosting;

public class ProductionGuardsTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class KmsLike : IMasterKeyProvider
    {
        private readonly LocalMasterKeyProvider _inner = new(RandomNumberGenerator.GetBytes(32), "kms:test");
        public string MasterKeyRef => _inner.MasterKeyRef;
        public bool IsProductionGrade => true;
        public Task<byte[]> WrapAsync(ReadOnlyMemory<byte> dataKey, string context, CancellationToken ct) => _inner.WrapAsync(dataKey, context, ct);
        public Task<byte[]> UnwrapAsync(ReadOnlyMemory<byte> wrappedKey, string masterKeyRef, string context, CancellationToken ct) =>
            _inner.UnwrapAsync(wrappedKey, masterKeyRef, context, ct);
    }

    private static ServiceProvider Services(IMasterKeyProvider keys, int absenceMinutes, InvoiceOS.Infrastructure.Audit.IAuditAnchorSink? anchors = null)
    {
        var sc = new ServiceCollection().AddSingleton(keys).AddSingleton(new SubmissionPolicy(TimeSpan.FromMinutes(absenceMinutes)));
        if (anchors is not null) sc.AddSingleton(anchors);
        return sc.BuildServiceProvider();
    }

    private sealed class WormLike : InvoiceOS.Infrastructure.Audit.IAuditAnchorSink
    {
        public string Kind => "S3_OBJECT_LOCK";
        public bool IsWorm => true;
        public Task<string> WriteAsync(InvoiceOS.Infrastructure.Audit.AuditAnchor anchor, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<InvoiceOS.Infrastructure.Audit.AnchorRead> ListAsync(Guid? tenant, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void Production_worker_requires_a_worm_audit_anchor_sink()
    {
        var prod = new Env(Environments.Production);
        Assert.Contains("audit anchor", Assert.Throws<InvalidOperationException>(() =>
            ProductionGuards.Enforce(Services(new KmsLike(), 60), prod, requireAuditAnchor: true)).Message);
        var file = new InvoiceOS.Infrastructure.Audit.FileAnchorSink(Path.GetTempPath());
        Assert.Contains("audit anchor", Assert.Throws<InvalidOperationException>(() =>
            ProductionGuards.Enforce(Services(new KmsLike(), 60, file), prod, requireAuditAnchor: true)).Message);
        ProductionGuards.Enforce(Services(new KmsLike(), 60, new WormLike()), prod, requireAuditAnchor: true);
        ProductionGuards.Enforce(Services(new KmsLike(), 60), prod); // the API does not anchor
        ProductionGuards.Enforce(Services(new KmsLike(), 0, file), new Env(Environments.Development), requireAuditAnchor: true);
    }

    [Fact]
    public void Production_refuses_local_master_key_and_short_absence_proof_delay()
    {
        var local = new LocalMasterKeyProvider(RandomNumberGenerator.GetBytes(32), "local:test");
        var prod = new Env(Environments.Production);
        Assert.Contains("master key", Assert.Throws<InvalidOperationException>(() => ProductionGuards.Enforce(Services(local, 60), prod)).Message);
        Assert.Contains("AbsenceProofMinutes", Assert.Throws<InvalidOperationException>(() => ProductionGuards.Enforce(Services(new KmsLike(), 0), prod)).Message);
        ProductionGuards.Enforce(Services(new KmsLike(), 60), prod);
        // Development and the test hosts may use local keys and zero delays.
        ProductionGuards.Enforce(Services(local, 0), new Env(Environments.Development));
    }
}
