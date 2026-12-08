using Dapper;
using InvoiceOS.KsefContracts;
using Npgsql;

namespace InvoiceOS.KsefGateway;

public sealed record ConnectionContext(string Environment, string ContextNip, string? AuthMethod, bool IsDemo);

/// <summary>Transaction runner for a schema protected by RLS keyed on per-transaction settings (<c>{prefix}.tenant_id</c>,
/// <c>{prefix}.company_id</c>), set with is_local so pooled connections never carry them over.</summary>
public sealed class ScopedDb(NpgsqlDataSource dataSource, string settingPrefix) : IAsyncDisposable
{
    public NpgsqlDataSource DataSource => dataSource;

    public async Task<T> InScopeAsync<T>(Guid tenant, Guid company, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(
            $"SELECT set_config('{settingPrefix}.tenant_id', @t, true), set_config('{settingPrefix}.company_id', @c, true)",
            new { t = tenant.ToString("D"), c = company.ToString("D") }, tx, cancellationToken: ct));
        var result = await work(conn, tx);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<T> WithoutScopeAsync<T>(Func<NpgsqlConnection, Task<T>> work, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await work(conn);
    }

    public ValueTask DisposeAsync() => dataSource.DisposeAsync();
}

/// <summary>Database access of a gateway process (role invoiceos_gw_read or invoiceos_gw_write). Connection state, revocation epoch, kill
/// switches, approvals and the production gate are re-checked through SECURITY DEFINER functions on every request.</summary>
public sealed class GatewayDb(ScopedDb db)
{
    public ScopedDb Scoped => db;

    public async Task<ConnectionContext> RequireConnectionAsync(ConnectionRef c, string purpose, CancellationToken ct)
    {
        var row = await db.WithoutScopeAsync(conn => conn.QuerySingleAsync<(bool Ok, string Reason, string? Environment, string? ContextNip, string? AuthMethod, bool IsDemo)>(
            new CommandDefinition("SELECT ok, reason, environment, context_nip, auth_method, is_demo FROM app.gateway_connection_context(@t, @c, @conn, @purpose, @epoch)",
                new { t = c.TenantId, c = c.CompanyId, conn = c.ConnectionId, purpose, epoch = c.Epoch }, cancellationToken: ct)), ct);
        if (!row.Ok) throw GatewayFault.Refused(row.Reason);
        if (string.IsNullOrWhiteSpace(row.ContextNip)) throw GatewayFault.Refused("CONNECTION_CONTEXT_MISSING");
        return new ConnectionContext(row.Environment!, row.ContextNip, row.AuthMethod, row.IsDemo);
    }

    public async Task<(string KeyRef, byte[] Ciphertext)> GetCredentialAsync(ConnectionRef c, string purpose, CancellationToken ct)
    {
        try
        {
            var row = await db.WithoutScopeAsync(conn => conn.QuerySingleOrDefaultAsync<(string KeyRef, byte[] Ciphertext)?>(
                new CommandDefinition("SELECT key_ref, ciphertext FROM app.gateway_get_credential(@t, @c, @conn, @purpose, @epoch)",
                    new { t = c.TenantId, c = c.CompanyId, conn = c.ConnectionId, purpose, epoch = c.Epoch }, cancellationToken: ct)), ct);
            return row ?? throw GatewayFault.Refused("CREDENTIAL_MISSING");
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            throw GatewayFault.Refused(e.MessageText);
        }
    }

    public async Task StoreCredentialAsync(ConnectionRef c, string purpose, string keyRef, byte[] ciphertext, CancellationToken ct)
    {
        try
        {
            await db.WithoutScopeAsync(conn => conn.ExecuteAsync(new CommandDefinition(
                "SELECT app.gateway_store_credential(@t, @c, @conn, @purpose, @epoch, @keyRef, @ciphertext)",
                new { t = c.TenantId, c = c.CompanyId, conn = c.ConnectionId, purpose, epoch = c.Epoch, keyRef, ciphertext }, cancellationToken: ct)), ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            throw GatewayFault.Refused(e.MessageText);
        }
    }

    /// <summary>Independent pre-send check: approved version and hash, single attempt in Submitting under this fencing token, connection
    /// state, and the production gate (release flag AND customer grant).</summary>
    public async Task<string> CheckSubmissionAsync(SubmitInvoiceRequest r, bool releaseAllowsProd, CancellationToken ct)
    {
        var row = await db.WithoutScopeAsync(conn => conn.QuerySingleAsync<(bool Ok, string Reason, string? Environment)>(new CommandDefinition(
            "SELECT ok, reason, environment FROM app.gateway_check_submission(@t, @c, @invoice, @attempt, @sha, @conn, @epoch, @token, @prod)",
            new
            {
                t = r.Connection.TenantId, c = r.Connection.CompanyId, invoice = r.InvoiceId, attempt = r.AttemptId, sha = r.XmlSha256Hex,
                conn = r.Connection.ConnectionId, epoch = r.Connection.Epoch, token = r.FencingToken, prod = releaseAllowsProd,
            }, cancellationToken: ct)), ct);
        if (!row.Ok) throw GatewayFault.Refused(row.Reason);
        return row.Environment!;
    }

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        try { return await db.WithoutScopeAsync(conn => conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: ct)), ct) == 1; }
        catch (NpgsqlException) { return false; }
    }
}
