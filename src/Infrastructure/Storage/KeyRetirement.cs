using System.Security.Cryptography;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace InvoiceOS.Infrastructure.Storage;

/// <param name="DestructionGraceDays">Days a retired (DECRYPT_ONLY) tenant key stays usable once nothing references it. Null: key
/// destruction is disabled (Platform:TenantKeyDestructionGraceDays has no default).</param>
/// <param name="ReencryptBatch">Objects re-encrypted per scheduler run.</param>
public sealed record KeyRetirementPolicy(int? DestructionGraceDays, int ReencryptBatch = 200);

/// <summary>
/// Finishes a tenant data-key rotation (migration 0032, runbook §5.2): re-encrypts objects still under a retired key onto the active
/// key and, when a grace period is configured, destroys retired keys that no object with a blob references any more.
/// Each object is decrypted and checked against its recorded SHA-256 and size, encrypted into a new write-once blob, decrypted again and
/// checked, then swapped in by compare-and-swap; the old blob is deleted only after the swap committed. Plaintext never leaves the
/// worker's temporary directory (files are deleted on close). Logs carry ids and counts only.
/// </summary>
public sealed class KeyRetirementService(Db worker, IBlobStore blobs, TenantKeyRing keys, KeyRetirementPolicy policy, ILogger<KeyRetirementService> log)
{
    public sealed record Result(int Reencrypted, int Skipped, int Failed, int KeysDestroyed);

    public sealed record Status(long DecryptOnlyKeys, long ObjectsPending, long DestroyedKeys);

    public async Task<Status> StatusAsync(CancellationToken ct)
    {
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleAsync<Status>(new CommandDefinition(
            "SELECT decrypt_only_keys AS decryptonlykeys, objects_pending AS objectspending, destroyed_keys AS destroyedkeys FROM app.key_retirement_status()",
            cancellationToken: ct));
    }

    /// <param name="tenant">Limit to one office (null: every office).</param>
    public async Task<Result> RunAsync(Guid? tenant, CancellationToken ct)
    {
        List<(Guid TenantId, Guid CompanyId, Guid Id, string StorageKey, Guid KeyId)> rows;
        await using (var conn = await worker.DataSource.OpenConnectionAsync(ct))
        {
            rows = (await conn.QueryAsync<(Guid, Guid, Guid, string, Guid)>(new CommandDefinition(
                "SELECT tenant_id, company_id, id, storage_key, key_id FROM app.objects_to_reencrypt(@tenant, @n)",
                new { tenant, n = Math.Clamp(policy.ReencryptBatch, 1, 1000) }, cancellationToken: ct))).ToList();
        }
        int ok = 0, skipped = 0, failed = 0;
        var perTenant = new Dictionary<Guid, int>();
        foreach (var o in rows)
        {
            try
            {
                if (await ReencryptAsync(o.TenantId, o.CompanyId, o.Id, o.StorageKey, o.KeyId, ct))
                {
                    ok++;
                    perTenant[o.TenantId] = perTenant.GetValueOrDefault(o.TenantId) + 1;
                }
                else skipped++;
            }
            catch (Exception e) when (e is CryptographicException or IOException or InvalidDataException or AppException)
            {
                failed++;
                log.LogWarning("Re-encryption of object {ObjectId} (office {TenantId}) failed: {Error}; left on its retired key",
                    o.Id, o.TenantId, e.GetType().Name);
            }
        }
        foreach (var (office, n) in perTenant)
        {
            await worker.RunAsync(AccessContext.System(office, null, ActorKind.Worker), async s =>
            {
                await s.AuditAsync("security.objects_reencrypted", "office", office.ToString(), null, new { objects = n });
                return 0;
            }, ct);
        }

        var destroyed = 0;
        if (policy.DestructionGraceDays is { } grace)
        {
            List<(Guid TenantId, Guid KeyId)> due;
            await using (var conn = await worker.DataSource.OpenConnectionAsync(ct))
            {
                due = (await conn.QueryAsync<(Guid, Guid)>(new CommandDefinition("SELECT tenant_id, key_id FROM app.tenant_keys_to_destroy(@tenant, @grace, 100)",
                    new { tenant, grace }, cancellationToken: ct))).ToList();
            }
            foreach (var (office, keyId) in due)
            {
                var done = await worker.RunAsync(AccessContext.System(office, null, ActorKind.Worker), async s =>
                {
                    if (!await s.ExecuteScalarAsync<bool>("SELECT app.destroy_tenant_key(@keyId, @grace)", new { keyId, grace })) return false;
                    await s.AuditAsync("security.data_key_destroyed", "office", office.ToString(), null, new { keyId });
                    return true;
                }, ct);
                if (done)
                {
                    destroyed++;
                    keys.Evict(office);
                }
            }
        }
        if (ok + skipped + failed + destroyed > 0)
            log.LogInformation("Key retirement: reencrypted={Reencrypted} skipped={Skipped} failed={Failed} keysDestroyed={Destroyed}", ok, skipped, failed, destroyed);
        return new Result(ok, skipped, failed, destroyed);
    }

    /// <returns>True when the object now points at a blob under the active key; false when it changed meanwhile (nothing to do now).</returns>
    private async Task<bool> ReencryptAsync(Guid tenant, Guid company, Guid id, string oldStorageKey, Guid oldKeyId, CancellationToken ct)
    {
        var prefix = $"t/{tenant:N}/c/{company:N}/";
        var slash = oldStorageKey.LastIndexOf('/');
        if (!oldStorageKey.StartsWith(prefix, StringComparison.Ordinal) || slash < prefix.Length - 1)
            throw new InvalidDataException("Storage key outside the object's tenant and company prefix.");
        var newStorageKey = $"{oldStorageKey[..(slash + 1)]}{id:N}.{Guid.CreateVersion7():N}";
        var binding = ObjectCipher.Binding(tenant, company, id);
        var dir = Path.GetTempPath();
        await using var plain = new FileStream(Path.Combine(dir, "ios-rk-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await using var enc = new FileStream(Path.Combine(dir, "ios-rk-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        // 1. Decrypt through the normal read path (verifies hash and size) and take the active key, in the office's context.
        var storage = new ObjectStorage(blobs, keys);
        var (meta, newKeyId, newKey, currentKeyId) = await worker.RunAsync(AccessContext.System(tenant, company, ActorKind.Worker), async s =>
        {
            var current = await s.QuerySingleOrDefaultAsync<(Guid KeyId, string StorageKey)>(
                "SELECT key_id, storage_key FROM app.objects WHERE company_id = @company AND id = @id", new { company, id });
            var m = await storage.ReadAsync(s, company, id, plain);
            var (k, key) = await keys.ActiveKeyAsync(s);
            return (m, k, key, current.StorageKey == oldStorageKey ? current.KeyId : Guid.Empty);
        }, ct);
        if (currentKeyId != oldKeyId || newKeyId == oldKeyId) return false;

        // 2. Encrypt under the active key; the plaintext hash must be the recorded one.
        plain.Position = 0;
        var (sha, len) = await ObjectCipher.EncryptAsync(plain, enc, newKey, binding, ct);
        if (!CryptographicOperations.FixedTimeEquals(sha, meta.Sha256) || len != meta.Size)
            throw new CryptographicException("Re-encrypted plaintext does not match the recorded hash.");

        // 3. Decrypt the new ciphertext once more before it is trusted.
        enc.Position = 0;
        await using (var check = new HashingWriteStream(Stream.Null))
        {
            await ObjectCipher.DecryptAsync(enc, check, newKey, binding, ct);
            if (!CryptographicOperations.FixedTimeEquals(check.Hash(), meta.Sha256) || check.Written != meta.Size)
                throw new CryptographicException("Re-encrypted object failed verification.");
        }

        // 4. New write-once blob, then compare-and-swap. On a definite "no" the new blob is removed; on an unknown outcome it is left
        //    (an orphan at worst, reported by the storage consistency check).
        enc.Position = 0;
        await blobs.PutAsync(newStorageKey, enc, ct);
        bool swapped;
        await using (var conn = await worker.DataSource.OpenConnectionAsync(ct))
        {
            swapped = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT app.record_object_reencryption(@tenant, @company, @id, @oldStorageKey, @oldKeyId, @newStorageKey, @newKeyId)",
                new { tenant, company, id, oldStorageKey, oldKeyId, newStorageKey, newKeyId }, cancellationToken: ct));
        }
        if (!swapped)
        {
            await blobs.DeleteAsync(newStorageKey, ct);
            return false;
        }
        await blobs.DeleteAsync(oldStorageKey, ct);
        return true;
    }
}
