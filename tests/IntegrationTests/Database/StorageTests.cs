using System.Security.Cryptography;
using System.Text;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

public class StorageTests(PostgresFixture db)
{
    [Fact]
    public async Task Filesystem_blob_delete_is_idempotent_and_confined_to_the_root()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "ios-blob-" + Guid.NewGuid().ToString("N"));
        var outside = root + "-outside.txt";
        try
        {
            var store = new InvoiceOS.Infrastructure.Storage.FileSystemBlobStore(root);
            await store.PutAsync("t/a/c/b/x", new MemoryStream([1, 2, 3]), ct);
            Assert.True(await store.ExistsAsync("t/a/c/b/x", ct));
            await store.DeleteAsync("t/a/c/b/x", ct);
            Assert.False(await store.ExistsAsync("t/a/c/b/x", ct));
            await store.DeleteAsync("t/a/c/b/x", ct); // second delete: no error

            await File.WriteAllTextAsync(outside, "keep", ct);
            foreach (var bad in new[] { "../" + Path.GetFileName(outside), "/etc/passwd", "t\\x" })
                await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(bad, ct));
            Assert.True(File.Exists(outside));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (File.Exists(outside)) File.Delete(outside);
        }
    }

    [Fact]
    public async Task Encrypted_roundtrip_large_object_and_ciphertext_does_not_contain_plaintext()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var storage = new ObjectStorage(new FileSystemBlobStore(db.BlobRoot), db.Keys);
        var content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<Faktura>DEMO-SYNTHETIC-MARKER</Faktura>", 10_000))); // ~400 KB, multiple chunks
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var stored = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "MANUAL_XML", "application/xml", content), ct);
        Assert.Equal(SHA256.HashData(content), stored.Sha256);

        var back = await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, stored.Id), ct);
        Assert.Equal(content, back);

        var key = await db.App.RunAsync(ctx, s => s.ExecuteScalarAsync<string>("SELECT storage_key FROM app.objects WHERE id = @Id", new { stored.Id }), ct);
        var raw = await File.ReadAllBytesAsync(Path.Combine(db.BlobRoot, key!), ct);
        Assert.Equal(-1, raw.AsSpan().IndexOf("DEMO-SYNTHETIC-MARKER"u8));
        Assert.Contains(t.ToString("N"), key, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_tenant_cannot_resolve_or_decrypt_and_tampering_or_swapping_is_detected()
    {
        var ct = TestContext.Current.CancellationToken;
        var ua = await db.NewUserAsync();
        var ub = await db.NewUserAsync();
        var ta = await db.NewOfficeAsync(ua);
        var tb = await db.NewOfficeAsync(ub);
        var ca = await db.NewCompanyAsync(ta, ua);
        var cb = await db.NewCompanyAsync(tb, ub);
        var storage = new ObjectStorage(new FileSystemBlobStore(db.BlobRoot), db.Keys);
        var a1 = await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => storage.PutBytesAsync(s, ca, "MANUAL_XML", "application/xml", "A1"u8.ToArray()), ct);
        var a2 = await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => storage.PutBytesAsync(s, ca, "MANUAL_XML", "application/xml", "A2"u8.ToArray()), ct);

        // Tenant B asking for A's object (even naming A's company id) gets not-found.
        var notFound = await Assert.ThrowsAsync<AppException>(() => db.App.RunAsync(PostgresFixture.OwnerContext(tb, ub, cb, ca), s => storage.ReadBytesAsync(s, ca, a1.Id), ct));
        Assert.Equal(AppErrorKind.NotFoundOrForbidden, notFound.Kind);

        // Swap ciphertext of a2 into a1's location: binding (object id) makes decryption fail.
        var keys = (await db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => s.QueryAsync<string>("SELECT storage_key FROM app.objects WHERE id = ANY(@ids) ORDER BY id", new { ids = new[] { a1.Id, a2.Id } }), ct)).ToList();
        var p1 = Path.Combine(db.BlobRoot, keys[0]);
        var p2 = Path.Combine(db.BlobRoot, keys[1]);
        var orig = await File.ReadAllBytesAsync(p1, ct);
        File.Copy(p2, p1, overwrite: true);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => storage.ReadBytesAsync(s, ca, a1.Id), ct));

        // Flip one ciphertext byte.
        orig[^20] ^= 0xFF;
        await File.WriteAllBytesAsync(p1, orig, ct);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => db.App.RunAsync(PostgresFixture.OwnerContext(ta, ua, ca), s => storage.ReadBytesAsync(s, ca, a1.Id), ct));
    }

    [Fact]
    public async Task Company_not_in_scope_cannot_store_objects()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c1 = await db.NewCompanyAsync(t, u);
        var c2 = await db.NewCompanyAsync(t, u);
        var storage = new ObjectStorage(new FileSystemBlobStore(db.BlobRoot), db.Keys);
        var only1 = new AccessContext { TenantId = t, UserId = u, Actor = ActorKind.User, Companies = new Dictionary<Guid, Permission> { [c1] = Permission.DocumentsImport } };
        await Assert.ThrowsAsync<AppException>(() => db.App.RunAsync(only1, s => storage.PutBytesAsync(s, c2, "MANUAL_XML", "application/xml", [1]), ct));
    }
}
