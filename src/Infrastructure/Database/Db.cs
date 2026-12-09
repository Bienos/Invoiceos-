using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using InvoiceOS.Application.Common;
using Npgsql;

namespace InvoiceOS.Infrastructure.Database;

/// <summary>Connection strings per database role. Each deployed process receives only the role it needs.</summary>
public sealed class DbOptions
{
    public string? App { get; set; }
    public string? Worker { get; set; }
    public string? GatewayRead { get; set; }
    public string? GatewayWrite { get; set; }
    /// <summary>Migration/owner role. Used only by the migrator entry point, never by request handling.</summary>
    public string? Owner { get; set; }
}

public enum DbRole
{
    App = 1,
    Worker = 2,
    GatewayRead = 3,
    GatewayWrite = 4,
    Owner = 5,
}

public static class DapperSetup
{
    private static int _done;

    public static void Ensure()
    {
        if (Interlocked.Exchange(ref _done, 1) == 1) return;
        SqlMapper.AddTypeHandler(new DateOnlyHandler());
        SqlMapper.AddTypeHandler(new NullableDateOnlyHandler());
        SqlMapper.AddTypeHandler(new DateTimeOffsetHandler());
        SqlMapper.AddTypeHandler(new NullableDateTimeOffsetHandler());
        SqlMapper.AddTypeHandler(new ArrayHandler<string>());
        SqlMapper.AddTypeHandler(new ArrayHandler<Guid>());
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    private sealed class DateOnlyHandler : SqlMapper.TypeHandler<DateOnly>
    {
        public override DateOnly Parse(object value) => value switch
        {
            DateOnly d => d,
            DateTime dt => DateOnly.FromDateTime(dt),
            _ => DateOnly.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture),
        };

        public override void SetValue(IDbDataParameter parameter, DateOnly value)
        {
            parameter.DbType = DbType.Date;
            parameter.Value = value;
        }
    }

    /// <summary>timestamptz is read by Npgsql as UTC DateTime; DTOs use DateTimeOffset. Writes are normalized to UTC (Npgsql rejects other offsets).</summary>
    private sealed class DateTimeOffsetHandler : SqlMapper.TypeHandler<DateTimeOffset>
    {
        public override DateTimeOffset Parse(object value) => value switch
        {
            DateTimeOffset d => d,
            DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime()),
            _ => DateTimeOffset.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture),
        };

        public override void SetValue(IDbDataParameter parameter, DateTimeOffset value) => parameter.Value = value.ToUniversalTime();
    }

    private sealed class NullableDateTimeOffsetHandler : SqlMapper.TypeHandler<DateTimeOffset?>
    {
        private static readonly DateTimeOffsetHandler Inner = new();
        public override DateTimeOffset? Parse(object value) => value is null or DBNull ? null : Inner.Parse(value);

        public override void SetValue(IDbDataParameter parameter, DateTimeOffset? value) =>
            parameter.Value = value.HasValue ? value.Value.ToUniversalTime() : DBNull.Value;
    }

    /// <summary>PostgreSQL arrays (text[], uuid[]) map to CLR arrays; reported field type is System.Array, so constructor mapping needs a handler.</summary>
    private sealed class ArrayHandler<T> : SqlMapper.TypeHandler<T[]>
    {
        public override T[] Parse(object value) => value switch
        {
            T[] a => a,
            Array a => a.Cast<T>().ToArray(),
            _ => throw new InvalidCastException("Unexpected array value."),
        };

        public override void SetValue(IDbDataParameter parameter, T[]? value) => parameter.Value = (object?)value ?? DBNull.Value;
    }

    private sealed class NullableDateOnlyHandler : SqlMapper.TypeHandler<DateOnly?>
    {
        public override DateOnly? Parse(object value) => value is null or DBNull ? null : value switch
        {
            DateOnly d => d,
            DateTime dt => DateOnly.FromDateTime(dt),
            _ => DateOnly.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture),
        };

        public override void SetValue(IDbDataParameter parameter, DateOnly? value)
        {
            parameter.DbType = DbType.Date;
            parameter.Value = value.HasValue ? value.Value : DBNull.Value;
        }
    }
}

/// <summary>
/// Opens role-specific connections and runs units of work inside one transaction with transaction-local RLS context.
/// The context is set with set_config(..., is_local => true) so a pooled connection can never carry it to the next lease.
/// </summary>
public sealed class Db : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    public DbRole Role { get; }
    internal const int DefaultClientCommandTimeoutSeconds = 30;
    internal const int WorkerClientCommandTimeoutSeconds = 330;

    public Db(string connectionString, DbRole role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        DapperSetup.Ensure();
        var b = new NpgsqlDataSourceBuilder(connectionString);
        b.ConnectionStringBuilder.ApplicationName ??= $"invoiceos-{role.ToString().ToLowerInvariant()}";
        // The server-side statement_timeout of each runtime role is authoritative (0007: app 30 s, worker 300 s). The client
        // default of 30 s would cut worker batches (large reconciliation merges) off long before the server limit, so the
        // worker's client timeout sits just above its server limit unless the connection string sets one explicitly.
        if (role == DbRole.Worker && b.ConnectionStringBuilder.CommandTimeout == DefaultClientCommandTimeoutSeconds)
            b.ConnectionStringBuilder.CommandTimeout = WorkerClientCommandTimeoutSeconds;
        _dataSource = b.Build();
        Role = role;
    }

    public NpgsqlDataSource DataSource => _dataSource;

    public Task<T> RunAsync<T>(AccessContext ctx, Func<DbSession, Task<T>> work, CancellationToken ct = default) =>
        RunAsync(ctx, work, IsolationLevel.ReadCommitted, ct);

    public async Task<T> RunAsync<T>(AccessContext ctx, Func<DbSession, Task<T>> work, IsolationLevel isolation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(isolation, ct);
        await ApplyContextAsync(conn, tx, ctx, ct);
        var session = new DbSession(conn, tx, ctx, ct);
        var result = await work(session);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task RunAsync(AccessContext ctx, Func<DbSession, Task> work, CancellationToken ct = default) =>
        RunAsync<bool>(ctx, async s => { await work(s); return true; }, ct);

    /// <summary>Calls without tenant context (SECURITY DEFINER identity entry points only).</summary>
    public async Task<T> RunSystemAsync<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var r = await work(conn, tx);
        await tx.CommitAsync(ct);
        return r;
    }

    internal static async Task ApplyContextAsync(NpgsqlConnection conn, NpgsqlTransaction tx, AccessContext ctx, CancellationToken ct)
    {
        var companies = "{" + string.Join(',', ctx.CompanyIds.Select(g => g.ToString())) + "}";
        await using var cmd = new NpgsqlCommand(
            "SELECT set_config('app.tenant_id', $1, true), set_config('app.company_ids', $2, true), set_config('app.user_id', $3, true), " +
            "set_config('app.actor_kind', $4, true), set_config('app.office_scope', $5, true)", conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter { Value = ctx.TenantId.ToString() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = companies });
        cmd.Parameters.Add(new NpgsqlParameter { Value = ctx.UserId?.ToString() ?? "" });
        cmd.Parameters.Add(new NpgsqlParameter { Value = ctx.Actor.ToString().ToLowerInvariant() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = ctx.OfficeScope ? "on" : "" });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}

/// <summary>One open transaction with verified access context.</summary>
public sealed class DbSession
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public NpgsqlConnection Connection { get; }
    public NpgsqlTransaction Transaction { get; }
    public AccessContext Context { get; }
    public CancellationToken Ct { get; }

    internal DbSession(NpgsqlConnection connection, NpgsqlTransaction transaction, AccessContext context, CancellationToken ct)
    {
        Connection = connection;
        Transaction = transaction;
        Context = context;
        Ct = ct;
    }

    private CommandDefinition Cmd(string sql, object? param) => new(sql, param, Transaction, cancellationToken: Ct);

    public Task<IEnumerable<T>> QueryAsync<T>(string sql, object? param = null) => Connection.QueryAsync<T>(Cmd(sql, param));
    /// <summary>Streams rows instead of buffering the whole result (for large scans; the connection is busy until enumeration ends).</summary>
    public IAsyncEnumerable<T> QueryStreamAsync<T>(string sql, object? param = null) => Connection.QueryUnbufferedAsync<T>(sql, param, Transaction);
    public Task<T?> QuerySingleOrDefaultAsync<T>(string sql, object? param = null) => Connection.QuerySingleOrDefaultAsync<T>(Cmd(sql, param));
    public Task<T> QuerySingleAsync<T>(string sql, object? param = null) => Connection.QuerySingleAsync<T>(Cmd(sql, param));
    public Task<T?> ExecuteScalarAsync<T>(string sql, object? param = null) => Connection.ExecuteScalarAsync<T>(Cmd(sql, param));
    public Task<int> ExecuteAsync(string sql, object? param = null) => Connection.ExecuteAsync(Cmd(sql, param));

    /// <summary>Appends a tamper-evident audit entry in the current transaction. Details are allowlisted metadata only.</summary>
    public Task AuditAsync(string action, string objectType, string? objectId, Guid? companyId, object? details = null)
    {
        var json = details is null ? "{}" : JsonSerializer.Serialize(details, Json);
        AuditDetails.EnsureSafe(json);
        return ExecuteAsync("SELECT app.audit(@action, @objectType, @objectId, @companyId, @details::jsonb)",
            new { action, objectType, objectId, companyId, details = json });
    }

    public static string ToJson(object value) => JsonSerializer.Serialize(value, Json);
}

/// <summary>Defence in depth for audit details: bounded size and no obvious payload (NIP-like, IBAN-like, long free text). Digit runs inside a
/// longer alphanumeric token (hashes, identifiers) are not identifiers on their own: a SHA-256 hex digest regularly contains ten consecutive
/// digits, and treating that as a NIP would make ordinary operations fail at random.</summary>
public static partial class AuditDetails
{
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![0-9A-Za-z])(?:[0-9]{10}|(?:PL)?[0-9]{26})(?![0-9A-Za-z])", System.Text.RegularExpressions.RegexOptions.CultureInvariant, 200)]
    private static partial System.Text.RegularExpressions.Regex Sensitive();

    public static void EnsureSafe(string json)
    {
        if (json.Length > 2048) throw new InvalidOperationException("Audit details too large.");
        if (Sensitive().IsMatch(json)) throw new InvalidOperationException("Audit details look like they contain an identifier or account number.");
    }
}
