using System.Security.Cryptography;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;

namespace InvoiceOS.Infrastructure.Storage;

/// <summary>
/// Post-restore blob/DB consistency check (runbook §3, gap OPS-1). Read-only: it never deletes or repairs anything.
/// 1. Every <c>app.objects</c> row that was not deliberately erased must have its blob (missing blobs fail the check).
/// 2. A sample of objects is decrypted under the tenant's key and compared with the recorded SHA-256 and size (mismatches fail).
/// 3. If the store can list keys, blobs with no metadata row are reported as orphans (expected after "blobs first, then DB"; they do
///    not fail the check) and leftover temporary uploads are counted.
/// Output carries ids and counts only, never contents or storage keys of other systems.
/// </summary>
public sealed class StorageConsistencyCheck(Db worker, IBlobStore blobs, TenantKeyRing keys)
{
    public sealed record Problem(string Kind, Guid TenantId, Guid CompanyId, Guid ObjectId);

    public sealed record Report(long Objects, long Erased, long Missing, int Sampled, int SampleFailures, long OrphanBlobs, long TempFiles,
        bool ListingSupported, IReadOnlyList<Problem> Problems)
    {
        /// <summary>Missing blobs or failed decryption/hash checks. Orphans and temporary files alone do not fail the check.</summary>
        public bool Ok => Missing == 0 && SampleFailures == 0;
    }

    private const int MaxReportedProblems = 200;

    /// <param name="tenant">Limit to one office (null: every office).</param>
    public async Task<Report> RunAsync(int sample, Guid? tenant, CancellationToken ct)
    {
        if (sample is < 0 or > 100_000) throw new ArgumentOutOfRangeException(nameof(sample));
        long objects = 0, erased = 0, missing = 0;
        var problems = new List<Problem>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        var present = new List<(Guid Tenant, Guid Company, Guid Id)>();
        (Guid T, Guid C, Guid I)? after = null;
        await using (var conn = await worker.DataSource.OpenConnectionAsync(ct))
        {
            while (true)
            {
                var page = (await conn.QueryAsync<(Guid TenantId, Guid CompanyId, Guid Id, string StorageKey, bool Erased)>(new CommandDefinition(
                    "SELECT tenant_id, company_id, id, storage_key, erased FROM app.objects_for_check(@only, @t, @c, @i, 2000)",
                    new { only = tenant, t = after?.T, c = after?.C, i = after?.I }, cancellationToken: ct))).ToList();
                if (page.Count == 0) break;
                foreach (var o in page)
                {
                    objects++;
                    known.Add(o.StorageKey);
                    if (o.Erased) { erased++; continue; }
                    if (await blobs.ExistsAsync(o.StorageKey, ct)) present.Add((o.TenantId, o.CompanyId, o.Id));
                    else
                    {
                        missing++;
                        if (problems.Count < MaxReportedProblems) problems.Add(new Problem("MISSING_BLOB", o.TenantId, o.CompanyId, o.Id));
                    }
                }
                var last = page[^1];
                after = (last.TenantId, last.CompanyId, last.Id);
            }
        }

        // Uniform random sample without replacement (Fisher-Yates prefix), decrypted through the normal read path.
        var n = Math.Min(sample, present.Count);
        for (var i = 0; i < n; i++)
        {
            var j = RandomNumberGenerator.GetInt32(i, present.Count);
            (present[i], present[j]) = (present[j], present[i]);
        }
        var storage = new ObjectStorage(blobs, keys);
        var failures = 0;
        foreach (var (t, c, id) in present.Take(n))
        {
            try
            {
                await worker.RunAsync(AccessContext.System(t, c, ActorKind.Worker), async s =>
                {
                    await storage.ReadAsync(s, c, id, Stream.Null);
                    return 0;
                }, ct);
            }
            catch (Exception e) when (e is CryptographicException or IOException or AppException)
            {
                failures++;
                if (problems.Count < MaxReportedProblems) problems.Add(new Problem("INTEGRITY_FAILED", t, c, id));
            }
        }

        long orphans = 0, temps = 0;
        var listing = blobs as IBlobListing;
        if (listing is not null)
        {
            await foreach (var key in listing.ListKeysAsync(tenant is { } one ? $"t/{one:N}/" : "t/", ct))
            {
                if (key.Contains(".tmp-", StringComparison.Ordinal)) temps++;
                else if (!known.Contains(key)) orphans++;
            }
        }
        return new Report(objects, erased, missing, n, failures, orphans, temps, listing is not null, problems);
    }
}
