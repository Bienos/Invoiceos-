using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Dapper;
using InvoiceOS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace InvoiceOS.Infrastructure.Audit;

/// <summary>One anchored audit-chain head: the hash of entry <see cref="Seq"/> of the tenant's chain at the time it was anchored.</summary>
public sealed record AuditAnchor(Guid TenantId, long Seq, string Hash, DateTimeOffset AnchoredAt)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Object key: one object per anchor, never overwritten.</summary>
    public string Key => $"audit-anchors/{TenantId:D}/{Seq.ToString("D19", CultureInfo.InvariantCulture)}.json";

    public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(new Body(1, TenantId, Seq, Hash, AnchoredAt), Json);

    public static AuditAnchor Parse(ReadOnlySpan<byte> bytes)
    {
        var b = JsonSerializer.Deserialize<Body>(bytes, Json) ?? throw new InvalidDataException("empty anchor");
        if (b.V != 1 || b.Seq <= 0 || b.Hash is not { Length: 64 } || !b.Hash.All(Uri.IsHexDigit)) throw new InvalidDataException("malformed anchor");
        return new AuditAnchor(b.TenantId, b.Seq, b.Hash.ToLowerInvariant(), b.AnchoredAt);
    }

    /// <summary>Same chain position and hash (the timestamp of a retried write may differ).</summary>
    public bool SamePoint(AuditAnchor other) => other.TenantId == TenantId && other.Seq == Seq && string.Equals(other.Hash, Hash, StringComparison.OrdinalIgnoreCase);

    private sealed record Body(int V, Guid TenantId, long Seq, string Hash, DateTimeOffset AnchoredAt);
}

/// <summary>
/// External, append-only store for audit anchors. A sink must refuse to replace an existing anchor; writing the same point again is a
/// no-op. Only a WORM sink (<see cref="IsWorm"/>) is evidence against an operator with database superuser rights.
/// </summary>
public interface IAuditAnchorSink
{
    /// <summary>Value recorded in app.audit_anchors.sink: S3_OBJECT_LOCK or FILE.</summary>
    string Kind { get; }
    bool IsWorm { get; }
    /// <summary>Writes the anchor and returns its reference. Throws <see cref="AuditAnchorConflictException"/> if a different anchor exists for the same point.</summary>
    Task<string> WriteAsync(AuditAnchor anchor, CancellationToken ct);
    /// <summary>Anchors in the sink, optionally for one tenant. Unreadable objects are returned as errors, not skipped.</summary>
    IAsyncEnumerable<AnchorRead> ListAsync(Guid? tenant, CancellationToken ct);
}

public sealed record AnchorRead(string Ref, AuditAnchor? Anchor, string? Error);

public sealed class AuditAnchorConflictException(string reference) : Exception($"A different audit anchor already exists at {reference}.")
{
    public string Reference { get; } = reference;
}

/// <summary>
/// S3 sink with Object Lock (AWS reference deployment, infra/aws/audit_anchor.tf). Each anchor is written once with If-None-Match: *
/// and a COMPLIANCE-mode retention, so neither the application nor an AWS administrator can change or delete it before the retention
/// ends. The worker's IAM policy has no delete permission.
/// </summary>
public sealed class S3ObjectLockAnchorSink(IAmazonS3 s3, string bucket, int retentionDays, TimeProvider time) : IAuditAnchorSink
{
    public string Kind => "S3_OBJECT_LOCK";
    public bool IsWorm => true;

    public async Task<string> WriteAsync(AuditAnchor anchor, CancellationToken ct)
    {
        if (retentionDays < 1) throw new InvalidOperationException("Audit anchor retention must be at least one day.");
        var key = anchor.Key;
        try
        {
            using var body = new MemoryStream(anchor.Serialize());
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket,
                Key = key,
                InputStream = body,
                ContentType = "application/json",
                IfNoneMatch = "*",
                ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
                ObjectLockMode = ObjectLockMode.Compliance,
                ObjectLockRetainUntilDate = time.GetUtcNow().UtcDateTime.AddDays(retentionDays),
            }, ct);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            var existing = await ReadAsync(key, ct);
            if (existing.Anchor is null || !existing.Anchor.SamePoint(anchor)) throw new AuditAnchorConflictException($"s3://{bucket}/{key}");
        }
        return $"s3://{bucket}/{key}";
    }

    public async IAsyncEnumerable<AnchorRead> ListAsync(Guid? tenant, [EnumeratorCancellation] CancellationToken ct)
    {
        var request = new ListObjectsV2Request { BucketName = bucket, Prefix = tenant is { } t ? $"audit-anchors/{t:D}/" : "audit-anchors/" };
        while (true)
        {
            var page = await s3.ListObjectsV2Async(request, ct);
            foreach (var o in page.S3Objects ?? []) yield return await ReadAsync(o.Key, ct);
            if (page.IsTruncated != true) yield break;
            request.ContinuationToken = page.NextContinuationToken;
        }
    }

    private async Task<AnchorRead> ReadAsync(string key, CancellationToken ct)
    {
        var reference = $"s3://{bucket}/{key}";
        try
        {
            using var res = await s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key, ChecksumMode = ChecksumMode.ENABLED }, ct);
            using var ms = new MemoryStream();
            await res.ResponseStream.CopyToAsync(ms, ct);
            if (ms.Length > 4096) return new AnchorRead(reference, null, "TOO_LARGE");
            var a = AuditAnchor.Parse(ms.ToArray());
            return a.Key == key ? new AnchorRead(reference, a, null) : new AnchorRead(reference, null, "KEY_MISMATCH");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException) { return new AnchorRead(reference, null, "MALFORMED"); }
    }
}

/// <summary>Local file sink (Compose and tests). Files are created exclusively, but anyone with file-system access can change them:
/// NOT WORM and refused in Production (ProductionGuards).</summary>
public sealed class FileAnchorSink(string root) : IAuditAnchorSink
{
    private readonly string _root = Path.GetFullPath(root);
    public string Kind => "FILE";
    public bool IsWorm => false;

    public async Task<string> WriteAsync(AuditAnchor anchor, CancellationToken ct)
    {
        var path = PathFor(anchor.Key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            await using var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await f.WriteAsync(anchor.Serialize(), ct);
            await f.FlushAsync(ct);
            f.Flush(flushToDisk: true);
        }
        catch (IOException) when (File.Exists(path))
        {
            var existing = Read(path);
            if (existing.Anchor is null || !existing.Anchor.SamePoint(anchor)) throw new AuditAnchorConflictException(path);
        }
        return "file:" + anchor.Key;
    }

    public async IAsyncEnumerable<AnchorRead> ListAsync(Guid? tenant, [EnumeratorCancellation] CancellationToken ct)
    {
        var dir = tenant is { } t ? PathFor($"audit-anchors/{t:D}") : PathFor("audit-anchors");
        if (!Directory.Exists(dir)) yield break;
        foreach (var path in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            yield return Read(path);
            await Task.Yield();
        }
    }

    private AnchorRead Read(string path)
    {
        var key = Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/');
        try
        {
            var a = AuditAnchor.Parse(File.ReadAllBytes(path));
            return a.Key == key ? new AnchorRead("file:" + key, a, null) : new AnchorRead("file:" + key, null, "KEY_MISMATCH");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException) { return new AnchorRead("file:" + key, null, "MALFORMED"); }
    }

    private string PathFor(string key)
    {
        var full = Path.GetFullPath(Path.Combine(_root, key));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException("anchor path outside root");
        return full;
    }
}

public sealed record AuditAnchorRun(int Anchored, int Broken, int Failed);

public sealed record AnchorProblem(Guid? TenantId, long? Seq, string Code, string? Ref);

public sealed record AuditAnchorReport(string Sink, bool SinkIsWorm, int Tenants, int AnchorsChecked, IReadOnlyList<AnchorProblem> Problems, int ErasedTenantAnchors = 0)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>Anchors verified chain heads to the external sink (worker scheduler) and verifies the chain against the sink (CLI).</summary>
public sealed class AuditAnchorService(Db worker, IAuditAnchorSink sink, TimeProvider time, ILogger<AuditAnchorService> log)
{
    /// <summary>Event id of a broken-chain alert; infra/aws/monitoring.tf matches on it.</summary>
    public static readonly EventId ChainBrokenEvent = new(4200, "AuditChainBroken");

    /// <summary>For each tenant whose chain advanced: verify the new segment, write the head to the sink, record it. A tenant whose
    /// segment does not verify is not anchored and is reported (the existing anchors keep proving the earlier state).</summary>
    public async Task<AuditAnchorRun> RunAsync(int limit, CancellationToken ct)
    {
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        var due = (await conn.QueryAsync<(Guid TenantId, long FromSeq, byte[] FromHash, long HeadSeq)>(new CommandDefinition(
            "SELECT tenant_id, from_seq, from_hash, head_seq FROM app.audit_anchor_due(@limit)", new { limit }, cancellationToken: ct))).ToList();
        int anchored = 0, broken = 0, failed = 0;
        foreach (var d in due)
        {
            var v = await conn.QuerySingleAsync<(long? BrokenSeq, long LastSeq, byte[] LastHash, long Entries)>(new CommandDefinition(
                "SELECT broken_seq, last_seq, last_hash, entries FROM app.audit_segment_verify(@TenantId, @FromSeq, @FromHash)",
                new { d.TenantId, d.FromSeq, d.FromHash }, cancellationToken: ct));
            if (v.BrokenSeq is not null)
            {
                broken++;
                log.LogError(ChainBrokenEvent, "Audit chain does not verify: tenant={TenantId} firstBrokenSeq={Seq}; not anchored", d.TenantId, v.BrokenSeq);
                continue;
            }
            if (v.LastSeq <= d.FromSeq) continue;
            var anchor = new AuditAnchor(d.TenantId, v.LastSeq, Convert.ToHexStringLower(v.LastHash), time.GetUtcNow());
            try
            {
                var reference = await sink.WriteAsync(anchor, ct);
                await conn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT app.record_audit_anchor(@t, @s, @h, @k, @r)",
                    new { t = d.TenantId, s = v.LastSeq, h = v.LastHash, k = sink.Kind, r = reference }, cancellationToken: ct));
                anchored++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                log.LogError(ChainBrokenEvent, "Audit anchor write failed: tenant={TenantId} seq={Seq} error={Error}", d.TenantId, v.LastSeq, ex.GetType().Name);
            }
        }
        return new AuditAnchorRun(anchored, broken, failed);
    }

    /// <summary>Read-only verification: every anchor in the sink must name an existing chain entry with the same hash, the chain must
    /// verify end to end, and every anchor recorded in the database must be present in the sink.</summary>
    public async Task<AuditAnchorReport> VerifyAsync(Guid? tenant, CancellationToken ct)
    {
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        var problems = new List<AnchorProblem>();
        var inSink = new HashSet<(Guid, long)>();
        var tenants = new HashSet<Guid>();
        var checkedCount = 0;
        var erasedAnchors = 0;
        var erased = (await conn.QueryAsync<Guid>(new CommandDefinition("SELECT tenant_id FROM app.erased_tenants()", cancellationToken: ct))).ToHashSet();
        await foreach (var r in sink.ListAsync(tenant, ct))
        {
            if (r.Anchor is not { } a) { problems.Add(new(null, null, "ANCHOR_UNREADABLE_" + r.Error, r.Ref)); continue; }
            if (erased.Contains(a.TenantId)) { erasedAnchors++; continue; } // office erased by an approved request (migration 0030)
            checkedCount++;
            tenants.Add(a.TenantId);
            inSink.Add((a.TenantId, a.Seq));
            var hash = await conn.ExecuteScalarAsync<byte[]?>(new CommandDefinition("SELECT app.audit_hash_at(@t, @s)", new { t = a.TenantId, s = a.Seq }, cancellationToken: ct));
            if (hash is null) problems.Add(new(a.TenantId, a.Seq, "CHAIN_ENTRY_MISSING", r.Ref));
            else if (!string.Equals(Convert.ToHexStringLower(hash), a.Hash, StringComparison.Ordinal)) problems.Add(new(a.TenantId, a.Seq, "HASH_MISMATCH", r.Ref));
        }
        var recorded = await conn.QueryAsync<(Guid TenantId, long Seq, byte[] Hash, string Sink, string SinkRef)>(new CommandDefinition(
            "SELECT tenant_id, seq, hash, sink, sink_ref FROM app.audit_anchors_recorded(@tenant)", new { tenant }, cancellationToken: ct));
        foreach (var x in recorded)
        {
            tenants.Add(x.TenantId);
            if (x.Sink == sink.Kind && !inSink.Contains((x.TenantId, x.Seq))) problems.Add(new(x.TenantId, x.Seq, "ANCHOR_MISSING_FROM_SINK", x.SinkRef));
        }
        foreach (var t in tenants.Order())
        {
            var broken = await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
                "SELECT broken_seq FROM app.audit_segment_verify(@t, 0, '\\x00'::bytea)", new { t }, cancellationToken: ct));
            if (broken is not null) problems.Add(new(t, broken, "CHAIN_BROKEN", null));
        }
        return new AuditAnchorReport(sink.Kind, sink.IsWorm, tenants.Count, checkedCount, problems, erasedAnchors);
    }
}

/// <summary>Configuration of the audit anchor sink (Platform:AuditAnchor*). Exactly one of bucket or directory, or none (disabled).</summary>
public static class AuditAnchorSinkFactory
{
    public static IAuditAnchorSink? Create(PlatformOptions p, TimeProvider time)
    {
        var hasBucket = !string.IsNullOrWhiteSpace(p.AuditAnchorBucket);
        var hasDir = !string.IsNullOrWhiteSpace(p.AuditAnchorDirectory);
        if (hasBucket && hasDir) throw new InvalidOperationException("Configure either Platform:AuditAnchorBucket or Platform:AuditAnchorDirectory, not both.");
        if (hasBucket)
        {
            if (p.AuditAnchorRetentionDays < 1) throw new InvalidOperationException("Platform:AuditAnchorRetentionDays must be set (≥ 1) with an anchor bucket.");
            return new S3ObjectLockAnchorSink(new AmazonS3Client(), p.AuditAnchorBucket!, p.AuditAnchorRetentionDays, time);
        }
        return hasDir ? new FileAnchorSink(p.AuditAnchorDirectory!) : null;
    }

    public static string Describe(IAuditAnchorSink? s) => s is null ? "disabled" : $"{s.Kind}{(s.IsWorm ? "" : " (not WORM)")}";
}
