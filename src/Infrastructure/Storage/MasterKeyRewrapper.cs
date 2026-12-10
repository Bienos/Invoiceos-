using System.Security.Cryptography;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace InvoiceOS.Infrastructure.Storage;

/// <summary>Re-wraps tenant data keys still recorded under a retired master key onto the current one (runbook §5.2). Run by the worker
/// scheduler. The data key itself never changes, so objects need no re-encryption. A key that fails to unwrap is left untouched and
/// counted; it never blocks the others.</summary>
public sealed class MasterKeyRewrapper(Db worker, IMasterKeyProvider master, ILogger<MasterKeyRewrapper> log)
{
    public sealed record Result(int Rewrapped, int Failed);

    public async Task<Result> RunAsync(int batch, CancellationToken ct)
    {
        await using var conn = await worker.DataSource.OpenConnectionAsync(ct);
        var rows = (await conn.QueryAsync<(Guid TenantId, Guid KeyId, byte[] Wrapped, string Ref)>(new CommandDefinition(
            "SELECT tenant_id, key_id, wrapped_key, master_key_ref FROM app.tenant_keys_for_rewrap(@current, @batch)",
            new { current = master.MasterKeyRef, batch }, cancellationToken: ct))).ToList();
        int ok = 0, failed = 0;
        foreach (var r in rows)
        {
            byte[]? dek = null;
            try
            {
                var context = TenantKeyRing.Context(r.TenantId);
                dek = await master.UnwrapAsync(r.Wrapped, r.Ref, context, ct);
                var wrapped = await master.WrapAsync(dek, context, ct);
                if (await conn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT app.rewrap_tenant_key(@TenantId, @KeyId, @Ref, @wrapped, @current)",
                        new { r.TenantId, r.KeyId, r.Ref, wrapped, current = master.MasterKeyRef }, cancellationToken: ct))) ok++;
            }
            catch (CryptographicException)
            {
                failed++;
                log.LogWarning("Tenant key {KeyId} could not be unwrapped under master key {Ref}; left unchanged", r.KeyId, r.Ref);
            }
            finally
            {
                if (dek is not null) CryptographicOperations.ZeroMemory(dek);
            }
        }
        return new Result(ok, failed);
    }
}
