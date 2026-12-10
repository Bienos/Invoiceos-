using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Features.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace InvoiceOS.Infrastructure;

/// <summary>
/// Startup checks shared by every process that holds financial data (API and worker). In Production a process refuses to start with
/// development-grade key material or with test-only timing that could declare an invoice absent from KSeF before KSeF registered it.
/// </summary>
public static class ProductionGuards
{
    /// <summary>Smallest delay after an unknown submission outcome before absence may be concluded, in Production.</summary>
    public static readonly TimeSpan MinProductionAbsenceProofDelay = TimeSpan.FromMinutes(30);

    public static void Enforce(IServiceProvider services, IHostEnvironment env, bool requireAuditAnchor = false)
    {
        if (!env.IsProduction()) return;
        if (!services.GetRequiredService<IMasterKeyProvider>().IsProductionGrade)
            throw new InvalidOperationException("Production requires a production-grade master key provider (KMS).");
        // G-4 (worker): the audit chain head must be anchored outside the database, in a WORM store.
        if (requireAuditAnchor && services.GetService<Audit.IAuditAnchorSink>() is not { IsWorm: true })
            throw new InvalidOperationException("Production requires a WORM audit anchor sink (Platform:AuditAnchorBucket with S3 Object Lock).");
        var policy = services.GetRequiredService<SubmissionPolicy>();
        if (policy.AbsenceProofDelay < MinProductionAbsenceProofDelay)
            throw new InvalidOperationException(
                $"Platform:AbsenceProofMinutes must be at least {MinProductionAbsenceProofDelay.TotalMinutes:0} in Production (configured {policy.AbsenceProofDelay.TotalMinutes:0}).");
    }
}
