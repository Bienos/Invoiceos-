using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Automate;
using InvoiceOS.Infrastructure.Features.Bank;
using InvoiceOS.Infrastructure.Features.Billing;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.Infrastructure.Features.Guard;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Features.Platform;
using InvoiceOS.Infrastructure.Gateways;
using InvoiceOS.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace InvoiceOS.Infrastructure;

/// <summary>Process-level settings shared by API and Worker. Secrets come from the environment / secret manager, never from the repository.</summary>
public sealed class PlatformOptions
{
    /// <summary>Local blob root (encrypted objects). In the AWS reference deployment this is an encrypted EFS mount (no S3 adapter yet).</summary>
    public string StorageRoot { get; set; } = Path.Combine(Path.GetTempPath(), "invoiceos-blobs");
    /// <summary>S3 bucket for encrypted object blobs. When set, blobs go to S3 instead of <see cref="StorageRoot"/>.</summary>
    public string? BlobBucket { get; set; }
    /// <summary>Optional key prefix inside <see cref="BlobBucket"/>.</summary>
    public string? BlobPrefix { get; set; }
    /// <summary>Optional KMS key for SSE-KMS on blob uploads (otherwise the bucket's default encryption applies).</summary>
    public string? BlobKmsKeyId { get; set; }
    /// <summary>Base64 256-bit master key for the local key provider. Development/test only; production requires a KMS-backed provider.</summary>
    public string? LocalMasterKey { get; set; }
    public string LocalMasterKeyRef { get; set; } = "local:v1";
    /// <summary>Bulk imports are refused once the month's documents would exceed the plan allowance by more than this (0-100 %).</summary>
    public int DocumentOverageTolerancePercent { get; set; } = Domain.Commercial.DocumentAllowance.DefaultTolerancePercent;
    /// <summary>Retired local master keys (decrypt-only during rotation): Platform:RetiredLocalMasterKeys:{n}:Key (base64) and :Ref.</summary>
    public List<RetiredLocalKey> RetiredLocalMasterKeys { get; set; } = [];
    /// <summary>Retired AWS KMS key ids (decrypt-only during rotation to a different KMS key; automatic KMS rotation needs none).</summary>
    public List<string> RetiredKmsKeyIds { get; set; } = [];
    /// <summary>S3 bucket with Object Lock for audit-chain anchors (production). Credentials from the SDK default chain (task role).</summary>
    public string? AuditAnchorBucket { get; set; }
    /// <summary>COMPLIANCE-mode retention of each anchor object in days (required with a bucket; legal period to be confirmed).</summary>
    public int AuditAnchorRetentionDays { get; set; }
    /// <summary>Local directory for audit anchors (development/Compose only; not WORM, refused in Production).</summary>
    public string? AuditAnchorDirectory { get; set; }
    /// <summary>AWS KMS key id/ARN for the production master key provider. Credentials come from the SDK default chain (task role).</summary>
    public string? KmsKeyId { get; set; }
    /// <summary>Signing secret of the DEMO payment provider (synthetic webhooks). Unset → payments unavailable.</summary>
    public string? DemoPaymentSecret { get; set; }
    /// <summary>Minutes after a send attempt before a conclusive KSeF miss proves absence (see SubmissionPolicy).</summary>
    public int AbsenceProofMinutes { get; set; } = 60;
    /// <summary>Days between the four-eyes approval of an office erasure and its execution. Unset = office erasure disabled
    /// (default; the period must be decided with legal counsel). Minimum 1.</summary>
    public int? TenantErasureGraceDays { get; set; }
    /// <summary>Days a retired tenant data key stays usable once no object references it; null (default) disables key destruction.</summary>
    public int? TenantKeyDestructionGraceDays { get; set; }
    /// <summary>Objects re-encrypted onto the active tenant key per hourly scheduler run.</summary>
    public int ReencryptBatchSize { get; set; } = 200;
    /// <summary>Days after which finished jobs of re-runnable kinds are purged (proposal, requires legal review; minimum 7).</summary>
    public int JobRetentionDays { get; set; } = 30;
}

public sealed class RetiredLocalKey
{
    public string Key { get; set; } = "";
    public string Ref { get; set; } = "";
}

/// <summary>Retention maintenance settings for the worker scheduler.</summary>
/// <summary>Monthly document allowance enforcement (Domain.Commercial.DocumentAllowance): bulk imports are refused above allowance + tolerance.</summary>
public sealed record DocumentVolumePolicy(int TolerancePercent = Domain.Commercial.DocumentAllowance.DefaultTolerancePercent);
public sealed record RetentionPolicy(int JobRetentionDays, int BatchSize = 500);

public static class DependencyInjection
{
    /// <summary>Registers infrastructure for one deployed process. Each process receives exactly one database role.</summary>
    public static IServiceCollection AddInvoiceOsInfrastructure(this IServiceCollection services, IConfiguration cfg, DbRole role)
    {
        var dbOpts = cfg.GetSection("Database").Get<DbOptions>() ?? new DbOptions();
        var platform = cfg.GetSection("Platform").Get<PlatformOptions>() ?? new PlatformOptions();
        var gateways = cfg.GetSection("Gateways").Get<GatewayOptions>() ?? new GatewayOptions();
        var cs = role switch
        {
            DbRole.App => dbOpts.App,
            DbRole.Worker => dbOpts.Worker,
            _ => throw new InvalidOperationException("Unsupported role for this registration."),
        };
        if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException($"Database:{role} connection string is not configured.");

        services.AddSingleton(platform);
        services.AddSingleton(gateways);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_ => new Db(cs, role));
        services.AddSingleton<IMasterKeyProvider>(_ =>
        {
            var hasKms = !string.IsNullOrWhiteSpace(platform.KmsKeyId);
            var hasLocal = !string.IsNullOrWhiteSpace(platform.LocalMasterKey);
            if (hasKms && hasLocal) throw new InvalidOperationException("Configure either Platform:KmsKeyId or Platform:LocalMasterKey, not both.");
            if (!hasKms && !hasLocal) throw new InvalidOperationException("No master key provider configured (Platform:KmsKeyId or, outside Production, Platform:LocalMasterKey).");
            Amazon.KeyManagementService.IAmazonKeyManagementService? kms = hasKms || platform.RetiredKmsKeyIds.Count > 0
                ? new Amazon.KeyManagementService.AmazonKeyManagementServiceClient() : null;
            IMasterKeyProvider current = hasKms
                ? new AwsKmsMasterKeyProvider(kms!, platform.KmsKeyId!)
                : LocalMasterKeyProvider.FromBase64(platform.LocalMasterKey!, platform.LocalMasterKeyRef);
            var retired = platform.RetiredLocalMasterKeys.Select(r => (IMasterKeyProvider)LocalMasterKeyProvider.FromBase64(r.Key, r.Ref))
                .Concat(platform.RetiredKmsKeyIds.Select(k => (IMasterKeyProvider)new AwsKmsMasterKeyProvider(kms!, k))).ToList();
            return retired.Count == 0 ? current : new MasterKeyRing(current, retired);
        });
        services.AddSingleton<TenantKeyRing>();
        services.AddSingleton<MasterKeyRewrapper>();
        services.AddSingleton(new KeyRetirementPolicy(platform.TenantKeyDestructionGraceDays is { } kg ? Math.Max(kg, 1) : null,
            Math.Clamp(platform.ReencryptBatchSize, 1, 1000)));
        services.AddSingleton<KeyRetirementService>();
        services.AddSingleton<StorageConsistencyCheck>();
        services.AddSingleton(new TenantErasurePolicy(platform.TenantErasureGraceDays is { } g ? Math.Max(g, 1) : null));
        services.AddSingleton<TenantErasureService>();
        var anchorSink = role == DbRole.Worker ? Audit.AuditAnchorSinkFactory.Create(platform, TimeProvider.System) : null;
        if (anchorSink is not null)
        {
            services.AddSingleton(anchorSink);
            services.AddSingleton<Audit.AuditAnchorService>();
        }
        services.AddSingleton<IBlobStore>(_ => string.IsNullOrWhiteSpace(platform.BlobBucket)
            ? new FileSystemBlobStore(platform.StorageRoot)
            : new S3BlobStore(new Amazon.S3.AmazonS3Client(), platform.BlobBucket!, platform.BlobPrefix, platform.BlobKmsKeyId));
        services.AddSingleton<ObjectStorage>();

        // Gateways (HTTP, HMAC-signed). Unconfigured gateways fail closed with GATEWAY_NOT_CONFIGURED.
        services.AddHttpClient("gateway-read", c => c.Timeout = TimeSpan.FromSeconds(Math.Clamp(gateways.TimeoutSeconds, 5, 300)));
        services.AddHttpClient("gateway-write", c => c.Timeout = TimeSpan.FromSeconds(Math.Clamp(gateways.TimeoutSeconds, 5, 300)));
        services.AddSingleton(sp => new HttpKsefReadGateway(new GatewayHttp(sp.GetRequiredService<IHttpClientFactory>().CreateClient("gateway-read"),
            gateways.ReadBaseUrl, gateways.ReadSecret, sp.GetRequiredService<TimeProvider>())));
        services.AddSingleton(sp => new HttpKsefWriteGateway(new GatewayHttp(sp.GetRequiredService<IHttpClientFactory>().CreateClient("gateway-write"),
            gateways.WriteBaseUrl, gateways.WriteSecret, sp.GetRequiredService<TimeProvider>())));
        services.AddSingleton<IKsefReadGatewayClient>(sp => sp.GetRequiredService<HttpKsefReadGateway>());
        services.AddSingleton<IKsefWriteGatewayClient>(sp => sp.GetRequiredService<HttpKsefWriteGateway>());
        services.AddSingleton<GatewayCredentialRouter>();

        // Payment provider: DEMO only when a synthetic signing secret is configured; no live provider in this build.
        if (!string.IsNullOrWhiteSpace(platform.DemoPaymentSecret)) services.AddSingleton<IPaymentProvider>(_ => new DemoPaymentProvider(platform.DemoPaymentSecret));

        // AI models: DEMO keyword model (DEMO companies only) and the private model port (unconfigured → fails closed).
        services.AddSingleton<IClassificationModel, DemoClassificationModel>();
        services.AddSingleton<IClassificationModel, UnconfiguredPrivateModel>();

        // Feature services (stateless; data access is per call through DbSession).
        services.AddSingleton<SubscriptionService>();
        services.AddSingleton<IdentityService>();
        services.AddSingleton<OfficeService>();
        services.AddSingleton<SupportService>();
        services.AddSingleton<CompanyService>();
        services.AddSingleton<WebhookService>();
        services.AddSingleton<DocumentService>();
        services.AddSingleton<ImportService>();
        services.AddSingleton<DocumentImportProcessor>();
        services.AddSingleton<ConnectionService>();
        services.AddSingleton<KsefSyncProcessor>();
        services.AddSingleton<ReconService>();
        services.AddSingleton<ReconRunProcessor>();
        services.AddSingleton<FindingService>();
        services.AddSingleton<MonthEndService>();
        services.AddSingleton<BankService>();
        services.AddSingleton<BankImportProcessor>();
        services.AddSingleton<ApprovalService>();
        services.AddSingleton<ApprovalWorkflow>();
        services.AddSingleton<ChartService>();
        services.AddSingleton<RuleSetService>();
        services.AddSingleton<PostingService>();
        services.AddSingleton<BillingMasterDataService>();
        services.AddSingleton<InvoiceService>();
        services.AddSingleton<RecurringService>();
        services.AddSingleton<OrderImportProcessor>();
        services.AddSingleton(new SubmissionPolicy(TimeSpan.FromMinutes(Math.Max(0, platform.AbsenceProofMinutes))));
        services.AddSingleton<SubmissionProcessor>();
        services.AddSingleton<AuditService>();
        services.AddSingleton<DataExportService>();
        services.AddSingleton<AiSuggestionService>();
        services.AddSingleton<TodayService>();
        services.AddSingleton<Jobs.JobClient>();
        services.AddSingleton<Jobs.JobRunner>();
        services.AddSingleton(new RetentionPolicy(Math.Max(7, platform.JobRetentionDays)));
        services.AddSingleton(new DocumentVolumePolicy(Math.Clamp(platform.DocumentOverageTolerancePercent, 0, 100)));
        services.AddSingleton<Jobs.JobScheduler>();
        return services;
    }
}
