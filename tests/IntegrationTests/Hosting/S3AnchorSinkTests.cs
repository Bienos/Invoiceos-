using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using InvoiceOS.Infrastructure.Audit;
using Xunit;

namespace InvoiceOS.IntegrationTests.Hosting;

/// <summary>S3 emulator (LocalStack, synthetic credentials, no AWS account) for the Object Lock audit anchor sink.</summary>
public sealed class LocalStackFixture : IAsyncLifetime
{
    private IContainer _container = null!;
    public IAmazonS3 S3 { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        _container = new ContainerBuilder("localstack/localstack:4.0@sha256:17c2f79ca4e1f804eb912291a19713d4134806325ef0d21d4c1053161dfa72d0")
            .WithEnvironment("SERVICES", "s3")
            .WithPortBinding(4566, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(4566).ForPath("/_localstack/health")))
            .Build();
        await _container.StartAsync();
        S3 = new AmazonS3Client(new BasicAWSCredentials("synthetic", "synthetic"), new AmazonS3Config
        {
            ServiceURL = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(4566)}",
            ForcePathStyle = true,
            AuthenticationRegion = "eu-central-1",
        });
    }

    public async ValueTask DisposeAsync()
    {
        S3?.Dispose();
        if (_container is not null) await _container.DisposeAsync();
    }
}

public class S3AnchorSinkTests(LocalStackFixture ls) : IClassFixture<LocalStackFixture>
{
    private async Task<string> LockedBucketAsync(CancellationToken ct)
    {
        var bucket = "anchors-" + Guid.NewGuid().ToString("N")[..12];
        await ls.S3.PutBucketAsync(new PutBucketRequest { BucketName = bucket, ObjectLockEnabledForBucket = true, BucketRegionName = "eu-central-1" }, ct);
        return bucket;
    }

    [Fact]
    public async Task Anchor_is_written_once_under_compliance_retention_and_cannot_be_replaced_or_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var bucket = await LockedBucketAsync(ct);
        var sink = new S3ObjectLockAnchorSink(ls.S3, bucket, 30, TimeProvider.System);
        var tenant = Guid.NewGuid();
        var a = new AuditAnchor(tenant, 42, new string('c', 64), DateTimeOffset.UtcNow);

        var reference = await sink.WriteAsync(a, ct);
        Assert.Equal($"s3://{bucket}/{a.Key}", reference);
        var retention = await ls.S3.GetObjectRetentionAsync(new GetObjectRetentionRequest { BucketName = bucket, Key = a.Key }, ct);
        Assert.Equal(ObjectLockRetentionMode.Compliance, retention.Retention.Mode);
        Assert.True(retention.Retention.RetainUntilDate > DateTime.UtcNow.AddDays(29));

        // Same point again (retry after a crash): accepted without a second object. Different hash: refused.
        Assert.Equal(reference, await sink.WriteAsync(a with { AnchoredAt = a.AnchoredAt.AddMinutes(1) }, ct));
        await Assert.ThrowsAsync<AuditAnchorConflictException>(() => sink.WriteAsync(a with { Hash = new string('d', 64) }, ct));
        var versions = await ls.S3.ListVersionsAsync(new ListVersionsRequest { BucketName = bucket, Prefix = a.Key }, ct);
        var version = Assert.Single(versions.Versions);

        // The locked version cannot be deleted, even with explicit credentials of the bucket owner.
        await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            ls.S3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = a.Key, VersionId = version.VersionId }, ct));

        var listed = new List<AnchorRead>();
        await foreach (var r in sink.ListAsync(tenant, ct)) listed.Add(r);
        Assert.True(Assert.Single(listed).Anchor!.SamePoint(a));
    }

    [Fact]
    public async Task Malformed_objects_under_the_anchor_prefix_are_reported_not_skipped()
    {
        var ct = TestContext.Current.CancellationToken;
        var bucket = await LockedBucketAsync(ct);
        var sink = new S3ObjectLockAnchorSink(ls.S3, bucket, 1, TimeProvider.System);
        var tenant = Guid.NewGuid();
        await ls.S3.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = $"audit-anchors/{tenant:D}/0000000000000000001.json", ContentBody = "{}" }, ct);
        var listed = new List<AnchorRead>();
        await foreach (var r in sink.ListAsync(tenant, ct)) listed.Add(r);
        Assert.Equal("MALFORMED", Assert.Single(listed).Error);
    }
}
