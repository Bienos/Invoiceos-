using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.IntegrationTests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Migration 0032: after a tenant key rotation the worker re-encrypts objects onto the active key (verified, compare-and-swap,
/// old blob removed) and, only when a grace period is configured, destroys retired keys nothing references any more.</summary>
public class KeyRetirementTests(PostgresFixture db)
{
    private KeyRetirementService Service(int? grace) =>
        new(db.Worker, new FileSystemBlobStore(db.BlobRoot), db.Keys, new KeyRetirementPolicy(grace, 1000), NullLogger<KeyRetirementService>.Instance);

    private async Task<(Guid T, Guid U, Guid C, ObjectStorage Storage, OfficeService Offices)> OfficeAsync()
    {
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        return (t, u, c, new ObjectStorage(new FileSystemBlobStore(db.BlobRoot), db.Keys),
            new OfficeService(db.App, db.Keys, TimeProvider.System, new SubscriptionService(TimeProvider.System)));
    }

    [Fact]
    public async Task Objects_move_to_the_active_key_and_the_retired_key_is_destroyed_only_after_the_grace_period()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, c, storage, offices) = await OfficeAsync();
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var a = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "MANUAL_XML", "application/xml", "<a>ORYGINAL-A</a>"u8.ToArray()), ct);
        var big = new byte[300 * 1024]; // several cipher chunks
        for (var i = 0; i < big.Length; i++) big[i] = (byte)(i * 31 % 251);
        var b = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "ERP_FILE", "text/csv", big), ct);
        var before = (await db.AdminQueryAsync<(Guid Id, string StorageKey, Guid KeyId, byte[] Sha)>(
            "SELECT id, storage_key, key_id, sha256 FROM app.objects WHERE tenant_id = @t", new { t })).ToDictionary(r => r.Id);

        var rotated = await db.App.RunAsync(ctx, offices.RotateDataKeyAsync, ct);
        var oldKey = before[a.Id].KeyId;

        // Destruction disabled (no grace period): objects are re-encrypted, the retired key stays.
        var run = await Service(null).RunAsync(t, ct);
        Assert.Equal(2, run.Reencrypted);
        Assert.Equal(0, run.Failed);
        Assert.Equal(0, run.KeysDestroyed);
        var after = (await db.AdminQueryAsync<(Guid Id, string StorageKey, Guid KeyId, byte[] Sha)>(
            "SELECT id, storage_key, key_id, sha256 FROM app.objects WHERE tenant_id = @t", new { t })).ToDictionary(r => r.Id);
        foreach (var id in new[] { a.Id, b.Id })
        {
            Assert.Equal(rotated.ActiveKeyId, after[id].KeyId);
            Assert.NotEqual(before[id].StorageKey, after[id].StorageKey);
            Assert.StartsWith($"t/{t:N}/c/{c:N}/", after[id].StorageKey);
            Assert.Equal(before[id].Sha, after[id].Sha);
            Assert.False(File.Exists(Path.Combine(db.BlobRoot, before[id].StorageKey)));
            Assert.True(File.Exists(Path.Combine(db.BlobRoot, after[id].StorageKey)));
        }
        Assert.Equal("<a>ORYGINAL-A</a>"u8.ToArray(), await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, a.Id), ct));
        Assert.Equal(big, await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, b.Id), ct));
        Assert.Equal(1, await db.AdminScalarAsync<long>(
            "SELECT count(*) FROM app.audit_log WHERE tenant_id = @t AND action = 'security.objects_reencrypted'", new { t }));
        Assert.Equal("DECRYPT_ONLY", await db.AdminScalarAsync<string>("SELECT status FROM app.tenant_keys WHERE tenant_id = @t AND key_id = @oldKey", new { t, oldKey }));
        Assert.Equal(0, (await Service(null).RunAsync(t, ct)).Reencrypted); // idempotent

        // Grace period configured but not yet elapsed: nothing is destroyed.
        Assert.Equal(0, (await Service(2).RunAsync(t, ct)).KeysDestroyed);
        await db.AdminExecAsync("UPDATE app.tenant_keys SET rotated_at = now() - interval '3 days' WHERE tenant_id = @t AND key_id = @oldKey", new { t, oldKey });
        var destroy = await Service(2).RunAsync(t, ct);
        Assert.Equal(1, destroy.KeysDestroyed);
        var key = (await db.AdminQueryAsync<(string Status, byte[] Wrapped)>(
            "SELECT status, wrapped_key FROM app.tenant_keys WHERE tenant_id = @t AND key_id = @oldKey", new { t, oldKey })).Single();
        Assert.Equal("DESTROYED", key.Status);
        Assert.Empty(key.Wrapped);
        Assert.Equal(1, await db.AdminScalarAsync<long>(
            "SELECT count(*) FROM app.audit_log WHERE tenant_id = @t AND action = 'security.data_key_destroyed'", new { t }));
        Assert.Equal("<a>ORYGINAL-A</a>"u8.ToArray(), await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, a.Id), ct));
        Assert.Equal(1, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.tenant_keys WHERE tenant_id = @t AND status = 'ACTIVE'", new { t }));
    }

    [Fact]
    public async Task A_key_still_referenced_is_never_destroyed_and_a_corrupt_blob_is_left_on_its_retired_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, c, storage, offices) = await OfficeAsync();
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var o = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "MANUAL_XML", "application/xml", "<a>USZKODZONY</a>"u8.ToArray()), ct);
        var (storageKey, oldKey) = (await db.AdminQueryAsync<(string, Guid)>("SELECT storage_key, key_id FROM app.objects WHERE id = @id", new { id = o.Id })).Single();
        await db.App.RunAsync(ctx, offices.RotateDataKeyAsync, ct);
        await db.AdminExecAsync("UPDATE app.tenant_keys SET rotated_at = now() - interval '30 days' WHERE tenant_id = @t AND key_id = @oldKey", new { t, oldKey });

        // Flip one ciphertext byte: decryption fails authentication, so nothing is rewritten and the key must stay.
        var path = Path.Combine(db.BlobRoot, storageKey);
        var bytes = await File.ReadAllBytesAsync(path, ct);
        bytes[^5] ^= 0x01;
        await File.WriteAllBytesAsync(path, bytes, ct);
        var blobsBefore = Directory.GetFiles(Path.GetDirectoryName(path)!).Length;

        var run = await Service(1).RunAsync(t, ct);
        Assert.Equal(1, run.Failed);
        Assert.Equal(0, run.Reencrypted);
        Assert.Equal(0, run.KeysDestroyed);
        Assert.Equal(blobsBefore, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
        var row = (await db.AdminQueryAsync<(string, Guid)>("SELECT storage_key, key_id FROM app.objects WHERE id = @id", new { id = o.Id })).Single();
        Assert.Equal((storageKey, oldKey), row);
        Assert.Equal("DECRYPT_ONLY", await db.AdminScalarAsync<string>("SELECT status FROM app.tenant_keys WHERE tenant_id = @t AND key_id = @oldKey", new { t, oldKey }));

        // The database refuses to destroy it directly as well.
        Assert.False(await db.Worker.RunAsync(InvoiceOS.Application.Common.AccessContext.System(t, null, InvoiceOS.Application.Common.ActorKind.Worker),
            s => s.ExecuteScalarAsync<bool>("SELECT app.destroy_tenant_key(@oldKey, 1)", new { oldKey }), ct));
    }

    [Fact]
    public async Task Only_the_reencryption_function_may_change_an_objects_blob_and_only_within_its_prefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, c, storage, offices) = await OfficeAsync();
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var o = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "MANUAL_XML", "application/xml", "<a>X</a>"u8.ToArray()), ct);
        var (storageKey, oldKey) = (await db.AdminQueryAsync<(string, Guid)>("SELECT storage_key, key_id FROM app.objects WHERE id = @id", new { id = o.Id })).Single();
        var rotated = await db.App.RunAsync(ctx, offices.RotateDataKeyAsync, ct);

        await using var wc = await db.Worker.DataSource.OpenConnectionAsync(ct);
        // Outside the object's tenant/company prefix.
        var bad = await Assert.ThrowsAsync<PostgresException>(() => wc.ExecuteScalarAsync<bool>(
            "SELECT app.record_object_reencryption(@t, @c, @id, @storageKey, @oldKey, @other, @newKey)",
            new { t, c, id = o.Id, storageKey, oldKey, other = $"t/{Guid.NewGuid():N}/c/{c:N}/x", newKey = rotated.ActiveKeyId }));
        Assert.Equal("22023", bad.SqlState);
        // Stale old storage key, or a target key that is not ACTIVE: no change.
        Assert.False(await wc.ExecuteScalarAsync<bool>("SELECT app.record_object_reencryption(@t, @c, @id, 'stale', @oldKey, @nk, @newKey)",
            new { t, c, id = o.Id, oldKey, nk = $"t/{t:N}/c/{c:N}/n1", newKey = rotated.ActiveKeyId }));
        Assert.False(await wc.ExecuteScalarAsync<bool>("SELECT app.record_object_reencryption(@t, @c, @id, @storageKey, @oldKey, @nk, @oldKey)",
            new { t, c, id = o.Id, storageKey, oldKey, nk = $"t/{t:N}/c/{c:N}/n2" }));
        Assert.Equal(storageKey, await db.AdminScalarAsync<string>("SELECT storage_key FROM app.objects WHERE id = @id", new { id = o.Id }));

        // Runtime roles have no UPDATE on objects; the app role cannot call the worker functions.
        var upd = await Assert.ThrowsAsync<PostgresException>(() => wc.ExecuteAsync("UPDATE app.objects SET storage_key = 'x' WHERE id = @id", new { id = o.Id }));
        Assert.Equal("42501", upd.SqlState);
        await using var ac = new NpgsqlConnection(db.AppConnectionString);
        await ac.OpenAsync(ct);
        foreach (var sql in new[]
                 {
                     "SELECT * FROM app.objects_to_reencrypt(NULL, 1)",
                     "SELECT app.record_object_reencryption(gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'a', gen_random_uuid(), 'b', gen_random_uuid())",
                     "SELECT * FROM app.tenant_keys_to_destroy(NULL, 1, 1)",
                     "SELECT app.destroy_tenant_key(gen_random_uuid(), 1)",
                     "SELECT * FROM app.key_retirement_status()",
                 })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ac.ExecuteAsync(sql));
            Assert.Equal("42501", ex.SqlState);
        }

        // Even the owner cannot change other columns through the re-encryption marker.
        var owner = await Assert.ThrowsAsync<PostgresException>(() => db.AdminExecAsync("""
            SET LOCAL ROLE invoiceos_owner;
            SELECT set_config('app.reencrypting_object', @marker, true);
            UPDATE app.objects SET sha256 = sha256(sha256) WHERE id = @id;
            """, new { marker = $"{t}|{c}|{o.Id}", id = o.Id }));
        Assert.Equal("42501", owner.SqlState);
    }

    [Fact]
    public async Task A_reader_that_resolved_the_old_blob_just_before_the_swap_follows_the_object_to_its_new_blob()
    {
        var ct = TestContext.Current.CancellationToken;
        var (t, u, c, storage, offices) = await OfficeAsync();
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var o = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "MANUAL_XML", "application/xml", "<a>W-TRAKCIE</a>"u8.ToArray()), ct);
        await db.App.RunAsync(ctx, offices.RotateDataKeyAsync, ct);

        // The reader's first blob open triggers the re-encryption, which swaps the row and deletes the blob the reader resolved.
        var racing = new RacingBlobStore(new FileSystemBlobStore(db.BlobRoot), () => Service(null).RunAsync(t, ct));
        var read = await db.App.RunAsync(ctx, s => new ObjectStorage(racing, db.Keys).ReadBytesAsync(s, c, o.Id), ct);
        Assert.Equal("<a>W-TRAKCIE</a>"u8.ToArray(), read);
        Assert.Equal(2, racing.Opens); // the stale open plus the retry on the new blob
    }

    private sealed class RacingBlobStore(IBlobStore inner, Func<Task> onFirstOpen) : IBlobStore
    {
        public int Opens;
        public string Name => inner.Name;
        public Task PutAsync(string key, Stream content, CancellationToken ct) => inner.PutAsync(key, content, ct);
        public Task<bool> ExistsAsync(string key, CancellationToken ct) => inner.ExistsAsync(key, ct);
        public Task DeleteAsync(string key, CancellationToken ct) => inner.DeleteAsync(key, ct);
        public async Task<Stream> OpenReadAsync(string key, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Opens) == 1) await onFirstOpen();
            return await inner.OpenReadAsync(key, ct);
        }
    }
}
