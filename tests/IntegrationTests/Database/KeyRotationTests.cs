using System.Security.Cryptography;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.IntegrationTests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace InvoiceOS.IntegrationTests.Database;

/// <summary>Migration 0027 (runbook §5.2/§5.3, gaps OPS-3 and OPS-4): tenant data-key rotation keeps old objects readable and
/// moves new objects to the new key; master-key re-wrap moves wrapped keys onto the current master key without touching objects.</summary>
public class KeyRotationTests(PostgresFixture db)
{
    [Fact]
    public async Task Rotating_the_tenant_key_keeps_old_objects_readable_and_new_objects_use_the_new_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var c = await db.NewCompanyAsync(t, u);
        var storage = new ObjectStorage(new FileSystemBlobStore(db.BlobRoot), db.Keys);
        var offices = new OfficeService(db.App, db.Keys, TimeProvider.System, new SubscriptionService(TimeProvider.System));
        var ctx = PostgresFixture.OwnerContext(t, u, c);

        var before = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "MANUAL_XML", "application/xml", "<a>PRZED-ROTACJA</a>"u8.ToArray()), ct);
        var rotated = await db.App.RunAsync(ctx, offices.RotateDataKeyAsync, ct);
        Assert.Equal(1, rotated.DecryptOnlyKeys);
        var after = await db.App.RunAsync(ctx, s => storage.PutBytesAsync(s, c, "MANUAL_XML", "application/xml", "<a>PO-ROTACJI</a>"u8.ToArray()), ct);

        Assert.Equal("<a>PRZED-ROTACJA</a>"u8.ToArray(), await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, before.Id), ct));
        Assert.Equal("<a>PO-ROTACJI</a>"u8.ToArray(), await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, after.Id), ct));

        var keys = (await db.AdminQueryAsync<(Guid KeyId, string Status, DateTime? RotatedAt)>(
            "SELECT key_id, status, rotated_at FROM app.tenant_keys WHERE tenant_id = @t", new { t })).ToList();
        Assert.Equal(2, keys.Count);
        var active = Assert.Single(keys, k => k.Status == "ACTIVE");
        var old = Assert.Single(keys, k => k.Status == "DECRYPT_ONLY");
        Assert.NotNull(old.RotatedAt);
        Assert.Equal(rotated.ActiveKeyId, active.KeyId);
        var objectKeys = (await db.AdminQueryAsync<(Guid Id, Guid KeyId)>("SELECT id, key_id FROM app.objects WHERE id = ANY(@ids)",
            new { ids = new[] { before.Id, after.Id } })).ToDictionary(r => r.Id, r => r.KeyId);
        Assert.Equal(old.KeyId, objectKeys[before.Id]);
        Assert.Equal(active.KeyId, objectKeys[after.Id]);

        var audited = await db.AdminScalarAsync<long>("SELECT count(*) FROM app.audit_log WHERE tenant_id = @t AND action = 'security.data_key_rotated'", new { t });
        Assert.Equal(1, audited);

        // A second rotation keeps exactly one ACTIVE key.
        await db.App.RunAsync(ctx, offices.RotateDataKeyAsync, ct);
        Assert.Equal(1, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.tenant_keys WHERE tenant_id = @t AND status = 'ACTIVE'", new { t }));
        Assert.Equal("<a>PRZED-ROTACJA</a>"u8.ToArray(), await db.App.RunAsync(ctx, s => storage.ReadBytesAsync(s, c, before.Id), ct));
    }

    [Fact]
    public async Task Rotation_requires_security_permission_and_acts_only_on_the_callers_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var u = await db.NewUserAsync();
        var t = await db.NewOfficeAsync(u);
        var other = await db.NewOfficeAsync(await db.NewUserAsync());
        var offices = new OfficeService(db.App, db.Keys, TimeProvider.System, new SubscriptionService(TimeProvider.System));
        var accountant = PostgresFixture.OwnerContext(t, u) with
        {
            Role = OfficeRole.Accountant,
            OfficePermissions = RolePermissions.Office(OfficeRole.Accountant),
        };
        var ex = await Assert.ThrowsAsync<AppException>(() => db.App.RunAsync(accountant, offices.RotateDataKeyAsync, ct));
        Assert.Equal("OFFICE_PERMISSION_DENIED", ex.Code);

        await db.App.RunAsync(PostgresFixture.OwnerContext(t, u), offices.RotateDataKeyAsync, ct);
        Assert.Equal(0, await db.AdminScalarAsync<long>("SELECT count(*) FROM app.tenant_keys WHERE tenant_id = @other AND status <> 'ACTIVE'", new { other }));

        // Without a user context the database function refuses (no rotation from webhook or system sessions).
        await using var conn = new NpgsqlConnection(db.AppConnectionString);
        await conn.OpenAsync(ct);
        var pg = await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteScalarAsync<Guid>(
            "SELECT app.rotate_tenant_key(@w, 'local:test')", new { w = new byte[64] }));
        Assert.Equal("42501", pg.SqlState);
    }

    [Fact]
    public async Task Worker_rewraps_keys_from_a_retired_master_key_and_objects_still_decrypt()
    {
        var ct = TestContext.Current.CancellationToken;
        var oldMaster = new LocalMasterKeyProvider(RandomNumberGenerator.GetBytes(32), "local:rot-old-" + Guid.NewGuid().ToString("N")[..8]);
        var newMaster = new LocalMasterKeyProvider(RandomNumberGenerator.GetBytes(32), "local:rot-new-" + Guid.NewGuid().ToString("N")[..8]);
        var oldRing = new TenantKeyRing(oldMaster, TimeProvider.System);

        var u = await db.NewUserAsync();
        var t = Guid.CreateVersion7();
        var (wrapped, mref) = await oldRing.NewWrappedKeyAsync(t, ct);
        await db.App.RunSystemAsync(async (cn, tx) => await cn.ExecuteScalarAsync<Guid>(
            "SELECT app.create_office(@t, @u, 'Biuro rotacja DEMO', NULL, true, 'BIURO', 14, @wrapped, @mref)", new { t, u, wrapped, mref }, tx));
        var c = await db.NewCompanyAsync(t, u);
        var ctx = PostgresFixture.OwnerContext(t, u, c);
        var stored = await db.App.RunAsync(ctx, s => new ObjectStorage(new FileSystemBlobStore(db.BlobRoot), oldRing)
            .PutBytesAsync(s, c, "MANUAL_XML", "application/xml", "<a>STARY-MASTER</a>"u8.ToArray()), ct);

        // Deployment now runs with the new master key as current and the old one retired (decrypt-only).
        var ring = new MasterKeyRing(newMaster, [oldMaster]);
        var rewrapper = new MasterKeyRewrapper(db.Worker, ring, NullLogger<MasterKeyRewrapper>.Instance);
        int total = 0;
        for (var i = 0; i < 20; i++)
        {
            var r = await rewrapper.RunAsync(1000, ct);
            total += r.Rewrapped;
            if (await db.AdminScalarAsync<string>("SELECT master_key_ref FROM app.tenant_keys WHERE tenant_id = @t", new { t }) == newMaster.MasterKeyRef) break;
        }
        Assert.True(total >= 1);
        Assert.Equal(newMaster.MasterKeyRef, await db.AdminScalarAsync<string>("SELECT master_key_ref FROM app.tenant_keys WHERE tenant_id = @t", new { t }));

        // The object decrypts with only the new master key configured: the data key itself did not change.
        var onlyNew = new ObjectStorage(new FileSystemBlobStore(db.BlobRoot), new TenantKeyRing(newMaster, TimeProvider.System));
        Assert.Equal("<a>STARY-MASTER</a>"u8.ToArray(), await db.App.RunAsync(ctx, s => onlyNew.ReadBytesAsync(s, c, stored.Id), ct));

        // Keys wrapped under an unknown master key are counted as failures and left untouched; the run does not stop.
        var stranger = new LocalMasterKeyProvider(RandomNumberGenerator.GetBytes(32), "local:rot-unknown-" + Guid.NewGuid().ToString("N")[..8]);
        var t2 = Guid.CreateVersion7();
        var (w2, r2) = await new TenantKeyRing(stranger, TimeProvider.System).NewWrappedKeyAsync(t2, ct);
        await db.App.RunSystemAsync(async (cn, tx) => await cn.ExecuteScalarAsync<Guid>(
            "SELECT app.create_office(@t2, @u, 'Biuro obce DEMO', NULL, true, 'BIURO', 14, @w2, @r2)", new { t2, u, w2, r2 }, tx));
        var failedRun = await rewrapper.RunAsync(1000, ct);
        Assert.True(failedRun.Failed >= 1);
        Assert.Equal(r2, await db.AdminScalarAsync<string>("SELECT master_key_ref FROM app.tenant_keys WHERE tenant_id = @t2", new { t2 }));

        // Compare-and-swap: a stale old reference changes nothing.
        await using var wc = await db.Worker.DataSource.OpenConnectionAsync(ct);
        var keyId = await db.AdminScalarAsync<Guid>("SELECT key_id FROM app.tenant_keys WHERE tenant_id = @t", new { t });
        Assert.False(await wc.ExecuteScalarAsync<bool>("SELECT app.rewrap_tenant_key(@t, @keyId, @oldRef, @w, 'local:x')",
            new { t, keyId, oldRef = oldMaster.MasterKeyRef, w = new byte[64] }));
        Assert.Equal(newMaster.MasterKeyRef, await db.AdminScalarAsync<string>("SELECT master_key_ref FROM app.tenant_keys WHERE tenant_id = @t", new { t }));
        var refs = (await wc.QueryAsync<(string Ref, long Keys)>("SELECT master_key_ref, keys FROM app.master_key_refs()")).ToList();
        Assert.DoesNotContain(refs, r => r.Ref == oldMaster.MasterKeyRef);
    }

    [Fact]
    public async Task App_role_cannot_call_worker_rewrap_functions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = new NpgsqlConnection(db.AppConnectionString);
        await conn.OpenAsync(ct);
        foreach (var sql in new[]
                 {
                     "SELECT * FROM app.tenant_keys_for_rewrap('x', 1)",
                     "SELECT app.rewrap_tenant_key(gen_random_uuid(), gen_random_uuid(), 'a', '\\x00'::bytea, 'b')",
                     "SELECT * FROM app.master_key_refs()",
                 })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync(sql));
            Assert.Equal("42501", ex.SqlState);
        }
    }
}

/// <summary>Master key ring configuration and unwrap routing (no database).</summary>
public class MasterKeyRingTests
{
    private static LocalMasterKeyProvider Key(string r) => new(RandomNumberGenerator.GetBytes(32), r);

    [Fact]
    public async Task Wraps_with_current_unwraps_retired_and_rejects_unknown_references()
    {
        var ct = TestContext.Current.CancellationToken;
        var old = Key("local:old");
        var cur = Key("local:new");
        var ring = new MasterKeyRing(cur, [old]);
        var dek = RandomNumberGenerator.GetBytes(32);

        var underOld = await old.WrapAsync(dek, "ctx", ct);
        Assert.Equal(dek, await ring.UnwrapAsync(underOld, "local:old", "ctx", ct));
        var underRing = await ring.WrapAsync(dek, "ctx", ct);
        Assert.Equal("local:new", ring.MasterKeyRef);
        Assert.Equal(dek, await cur.UnwrapAsync(underRing, "local:new", "ctx", ct));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => ring.UnwrapAsync(underOld, "local:gone", "ctx", ct));
        // Wrong context (another tenant) fails authentication even under a known key.
        await Assert.ThrowsAnyAsync<CryptographicException>(() => ring.UnwrapAsync(underOld, "local:old", "other", ct));
        Assert.False(ring.IsProductionGrade);
    }

    [Fact]
    public void Rejects_duplicate_or_current_reference_among_retired_keys()
    {
        Assert.Throws<InvalidOperationException>(() => new MasterKeyRing(Key("local:a"), [Key("local:a")]));
        Assert.Throws<InvalidOperationException>(() => new MasterKeyRing(Key("local:a"), [Key("local:b"), Key("local:b")]));
    }
}
