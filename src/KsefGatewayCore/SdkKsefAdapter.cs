using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Dapper;
using InvoiceOS.Domain.Common;
using InvoiceOS.KsefContracts;
using KSeF.Client.Api.Builders.Online;
using KSeF.Client.Api.Services;
using KSeF.Client.Core.Exceptions;
using KSeF.Client.Core.Interfaces;
using KSeF.Client.Core.Interfaces.Clients;
using KSeF.Client.Core.Interfaces.Services;
using KSeF.Client.Core.Models.ApiResponses;
using KSeF.Client.Core.Models.Authorization;
using KSeF.Client.Core.Models.Invoices;
using KSeF.Client.Core.Models.Sessions;
using KSeF.Client.Core.Models.Sessions.BatchSession;
using KSeF.Client.DI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace InvoiceOS.KsefGateway;

/// <summary>
/// KSeF access through the official MF C# SDK (vendor/ksef-client-csharp, KSeF.Client 2.11.0) for the TEST and PROD environments.
/// Only SDK-documented operations are used: token/XAdES authentication (AuthCoordinator), incremental export with
/// RestrictToPermanentStorageHwmDate, export status/parts (separately AES-256 encrypted parts of one tar.gz), online sessions
/// (form code from the invoice's own KodFormularza), session invoice status and UPO, and metadata query for content-hash lookup.
/// No base URL other than the SDK's official constants is ever used. This adapter has not been executed against KSeF from the coding
/// environment (no credentials): see BUILD_STATUS.md.
/// </summary>
public sealed class SdkKsefAdapter(GatewayHostOptions options, ScopedDb gw, SealingKeyRing keys, IHttpClientFactory httpFactory, TimeProvider time,
    ILogger<SdkKsefAdapter> log) : IKsefAdapter, IDisposable
{
    public const int PageSize = 100;
    public const string DownloadClientName = "ksef-export-download";
    private readonly ConcurrentDictionary<string, Lazy<ServiceProvider>> _environments = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TokenEntry> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _authLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new(StringComparer.Ordinal);

    private sealed record TokenEntry(string Access, DateTimeOffset AccessValidUntil, string? Refresh, DateTimeOffset? RefreshValidUntil);

    // ------------------------------------------------------------------ SDK plumbing

    private ServiceProvider Environment(string env) => _environments.GetOrAdd(env, e => new Lazy<ServiceProvider>(() =>
    {
        var baseUrl = e switch
        {
            "TEST" => KsefEnvironmentsUris.TEST,
            "PROD" => KsefEnvironmentsUris.PROD,
            _ => throw GatewayFault.Refused("ENVIRONMENT_NOT_SUPPORTED_BY_SDK_ADAPTER"),
        };
        var sc = new ServiceCollection();
        sc.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        sc.AddKSeFClient(o => o.BaseUrl = baseUrl);
        sc.AddCryptographyClient(CryptographyServiceWarmupMode.Disabled);
        return sc.BuildServiceProvider();
    })).Value;

    private static async Task<ICryptographyService> CryptoAsync(IServiceProvider sp, CancellationToken ct)
    {
        var crypto = sp.GetRequiredService<ICryptographyService>();
        if (!crypto.IsWarmedUp()) await crypto.WarmupAsync(ct);
        return crypto;
    }

    private static string TokenKey(GatewayCall call) =>
        $"{call.Context.Environment}:{call.Connection.TenantId:N}:{call.Connection.CompanyId:N}:{call.Connection.ConnectionId:N}:{call.Connection.Epoch}";

    private async Task<string> AccessTokenAsync(GatewayCall call, IServiceProvider sp, bool forceNew, CancellationToken ct)
    {
        var key = TokenKey(call);
        var now = time.GetUtcNow();
        TokenEntry? cached = null;
        if (!forceNew && _tokens.TryGetValue(key, out cached) && cached.AccessValidUntil > now.AddMinutes(2)) return cached.Access;
        var gate = _authLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            now = time.GetUtcNow();
            if (!forceNew && _tokens.TryGetValue(key, out cached) && cached.AccessValidUntil > now.AddMinutes(2)) return cached.Access;
            var coordinator = sp.GetRequiredService<IAuthCoordinator>();
            if (!forceNew && cached?.Refresh is { } refresh && cached.RefreshValidUntil > now.AddMinutes(1))
            {
                var renewed = await coordinator.RefreshAccessTokenAsync(refresh, ct);
                _tokens[key] = cached with { Access = renewed.Token, AccessValidUntil = renewed.ValidUntil };
                return renewed.Token;
            }
            using var credential = await call.LoadCredential(ct);
            AuthenticationOperationStatusResponse result = credential.Type switch
            {
                CredentialType.KsefToken => await coordinator.AuthKsefTokenAsync(AuthenticationTokenContextIdentifierType.Nip, call.Context.ContextNip, credential.Token!,
                    await CryptoAsync(sp, ct), EncryptionMethodEnum.Rsa, cancellationToken: ct),
                CredentialType.CertificatePkcs12 => await coordinator.AuthAsync(AuthenticationTokenContextIdentifierType.Nip, call.Context.ContextNip,
                    AuthenticationTokenSubjectIdentifierTypeEnum.CertificateSubject, xml => Task.FromResult(SignatureService.Sign(xml, credential.Certificate!)), verifyCertificateChain: false, cancellationToken: ct),
                _ => throw new GatewayFault(500, "CREDENTIAL_CORRUPT", "Unsupported credential type."),
            };
            _tokens[key] = new TokenEntry(result.AccessToken.Token, result.AccessToken.ValidUntil, result.RefreshToken?.Token, result.RefreshToken?.ValidUntil);
            return result.AccessToken.Token;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Runs one authenticated SDK operation. A 401 evicts the cached token and retries once (401 means the request was refused).</summary>
    private async Task<T> CallAsync<T>(GatewayCall call, Func<IKSeFClient, string, Task<T>> op, CancellationToken ct)
    {
        var sp = Environment(call.Context.Environment);
        for (var attempt = 0; ; attempt++)
        {
            await using var scope = sp.CreateAsyncScope();
            var client = scope.ServiceProvider.GetRequiredService<IKSeFClient>();
            var token = await AccessTokenAsync(call, scope.ServiceProvider, attempt > 0, ct);
            try
            {
                return await op(client, token);
            }
            catch (KsefApiException e) when (e.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _tokens.TryRemove(TokenKey(call), out _);
            }
        }
    }

    /// <summary>Maps SDK failures of operations that do not register anything in KSeF. Never 502/504: those mean "outcome unknown" to callers.</summary>
    private static Exception Map(Exception e) => e switch
    {
        GatewayFault => e,
        KsefRateLimitException r => new GatewayFault(429, "KSEF_RATE_LIMITED", "KSeF rate limit reached.", true, r.RetryAfterSeconds ?? (int)Math.Ceiling(r.RecommendedDelay.TotalSeconds)),
        KsefCircuitBreakerOpenException c => GatewayFault.Unavailable("KSEF_CIRCUIT_OPEN", "KSeF calls are paused after repeated failures.", c.RetryAfter is { } t ? (int)Math.Ceiling(t.TotalSeconds) : 30),
        KsefAuthenticationException a => new GatewayFault(424, "KSEF_AUTH_FAILED", $"KSeF authentication failed (status {a.StatusCode}).", false),
        KsefApiException k when k.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            new GatewayFault(424, "KSEF_UNAUTHORIZED", $"KSeF refused the credential or permission (HTTP {(int)k.StatusCode}).", false),
        KsefApiException k when (int)k.StatusCode >= 500 => GatewayFault.Unavailable("KSEF_UNAVAILABLE", $"KSeF error (HTTP {(int)k.StatusCode}).", 60),
        KsefApiException k => new GatewayFault(424, "KSEF_REQUEST_REJECTED", $"KSeF rejected the request (HTTP {(int)k.StatusCode}).", false),
        TimeoutException or HttpRequestException or TaskCanceledException => GatewayFault.Unavailable("KSEF_UNREACHABLE", "KSeF did not respond.", 60),
        _ => e,
    };

    private async Task<T> SafeAsync<T>(Func<Task<T>> op)
    {
        try { return await op(); }
        catch (Exception e) when (Map(e) is GatewayFault f && !ReferenceEquals(f, e)) { throw f; }
    }

    private static InvoiceSubjectType Subject(string s) => s switch
    {
        "Subject1" => InvoiceSubjectType.Subject1,
        "Subject2" => InvoiceSubjectType.Subject2,
        "Subject3" => InvoiceSubjectType.Subject3,
        "SubjectAuthorized" => InvoiceSubjectType.SubjectAuthorized,
        _ => throw GatewayFault.Invalid("SUBJECT_TYPE_INVALID", "Unknown subject type."),
    };

    private static byte[] KeyMaterial(EncryptionData e) => [.. e.CipherKey, .. e.CipherIv];
    private static (byte[] Key, byte[] Iv) SplitKey(byte[] material) => (material[..32], material[32..]);

    // ------------------------------------------------------------------ read: incremental export

    public Task<StartExportResponse> StartExportAsync(GatewayCall call, StartExportRequest r, CancellationToken ct) => SafeAsync(async () =>
    {
        var c = call.Connection;
        var crypto = await CryptoAsync(Environment(call.Context.Environment), ct);
        var encryption = crypto.GetEncryptionData();
        var request = new InvoiceExportRequest
        {
            Encryption = encryption.EncryptionInfo,
            CompressionType = CompressionType.TarGz,
            Filters = new InvoiceQueryFilters
            {
                SubjectType = Subject(r.SubjectType),
                DateRange = new DateRange { DateType = DateType.PermanentStorage, From = r.From, To = r.To, RestrictToPermanentStorageHwmDate = r.RestrictToHwm },
            },
        };
        var started = await CallAsync(call, (client, token) => client.ExportInvoicesAsync(request, token, ct), ct);
        if (string.IsNullOrWhiteSpace(started?.ReferenceNumber)) throw GatewayFault.Unavailable("KSEF_EMPTY_RESPONSE", "KSeF returned no export reference.");
        var reference = started.ReferenceNumber;
        var material = KeyMaterial(encryption);
        var sealedKey = keys.Seal(material, SealingKeyRing.Binding("export-key", c.TenantId, c.CompanyId, c.ConnectionId, reference));
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(material);
        await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO gw.export_operations (tenant_id, company_id, connection_id, reference_number, environment, subject_type, key_ref, sealed_key, expires_at)
            VALUES (@t, @c, @conn, @reference, @env, @st, @keyRef, @sealedKey, @expires)
            """, new
        {
            t = c.TenantId, c = c.CompanyId, conn = c.ConnectionId, reference, env = call.Context.Environment, st = r.SubjectType, keyRef = keys.ActiveKeyRef, sealedKey,
            expires = time.GetUtcNow().AddHours(options.ExportRetentionHours),
        }, tx, cancellationToken: ct)), ct);
        return new StartExportResponse(reference);
    });

    private sealed record OperationRow(string Status, string KeyRef, byte[] SealedKey, DateTimeOffset? UnpackStartedAt, int? StatusCode, int? PageCount, int? InvoiceCount,
        bool? IsTruncated, DateTimeOffset? LastPsd, DateTimeOffset? Hwm);

    private Task<OperationRow> OperationAsync(ConnectionRef c, string reference, CancellationToken ct) =>
        gw.InScopeAsync(c.TenantId, c.CompanyId, async (conn, tx) => await conn.QuerySingleOrDefaultAsync<OperationRow>(new CommandDefinition("""
            SELECT status, key_ref, sealed_key, unpack_started_at, status_code, page_count, invoice_count, is_truncated, last_psd, hwm
            FROM gw.export_operations WHERE connection_id = @conn AND reference_number = @reference
            """, new { conn = c.ConnectionId, reference }, tx, cancellationToken: ct))
            ?? throw new GatewayFault(404, "EXPORT_NOT_FOUND", "Export reference is unknown for this connection."), ct);

    private static ExportStatusResponse Cached(OperationRow op) => op.Status == "FAILED"
        ? new ExportStatusResponse("FAILED", op.StatusCode, null, null, null, null, null, 0)
        : new ExportStatusResponse("READY", op.StatusCode, null, op.IsTruncated, op.LastPsd, op.Hwm, op.InvoiceCount, op.PageCount ?? 0);

    public Task<ExportStatusResponse> ExportStatusAsync(GatewayCall call, string reference, CancellationToken ct) => SafeAsync(async () =>
    {
        var c = call.Connection;
        var op = await OperationAsync(c, reference, ct);
        if (op.Status is "UNPACKED" or "FAILED") return Cached(op);
        if (op.Status == "UNPACKING" && op.UnpackStartedAt > time.GetUtcNow().AddMinutes(-15))
            return new ExportStatusResponse("PROCESSING", null, "UNPACKING", null, null, null, null, 0);

        var st = await CallAsync(call, (client, token) => client.GetInvoiceExportStatusAsync(reference, token, ct), ct);
        var code = st.Status?.Code ?? 0;
        if (code == InvoiceExportStatusCodeResponse.ExportInProgress) return new ExportStatusResponse("PROCESSING", code, st.Status?.Description, null, null, null, null, 0);
        if (code == InvoiceExportStatusCodeResponse.FilterRangeOutOfAvailableData)
        {
            // The window starts after the current HWM: nothing new yet. The cursor does not move (no HWM is reported).
            await FinishAsync(c, reference, "UNPACKED", code, 0, 0, false, null, null, 0, ct);
            return new ExportStatusResponse("READY", code, st.Status?.Description, false, null, null, 0, 0);
        }
        if (code != InvoiceExportStatusCodeResponse.ExportSuccess || st.Package is null)
        {
            await FinishAsync(c, reference, "FAILED", code, null, null, null, null, null, 0, ct);
            return new ExportStatusResponse("FAILED", code, st.Status?.Description, null, null, null, null, 0);
        }
        if (st.Package.CompressionType != CompressionType.TarGz) throw new GatewayFault(424, "PACKAGE_COMPRESSION_UNEXPECTED", "Export package is not tar.gz as requested.");

        // Claim the unpacking (one gateway replica at a time; a stale claim is taken over after 15 minutes).
        var claimed = await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition("""
            UPDATE gw.export_operations SET status = 'UNPACKING', unpack_started_at = now()
            WHERE connection_id = @conn AND reference_number = @reference
              AND (status = 'STARTED' OR (status = 'UNPACKING' AND unpack_started_at < now() - interval '15 minutes'))
            """, new { conn = c.ConnectionId, reference }, tx, cancellationToken: ct)), ct);
        if (claimed == 0) return new ExportStatusResponse("PROCESSING", code, "UNPACKING", null, null, null, null, 0);

        try
        {
            // Unpacking continues even if the caller disconnects; bounded by its own timeout.
            using var unpackCts = new CancellationTokenSource(TimeSpan.FromMinutes(14));
            var (pages, invoices, issues) = await UnpackAsync(call, reference, op, st.Package, unpackCts.Token);
            if (issues > 0) log.LogWarning("Export {Reference} unpacked with {Issues} integrity issues", reference, issues);
            await FinishAsync(c, reference, "UNPACKED", code, pages, st.Package.InvoiceCount, st.Package.IsTruncated, st.Package.LastPermanentStorageDate,
                st.Package.PermanentStorageHwmDate, issues, ct);
            return new ExportStatusResponse("READY", code, st.Status?.Description, st.Package.IsTruncated, st.Package.LastPermanentStorageDate,
                st.Package.PermanentStorageHwmDate, st.Package.InvoiceCount, pages);
        }
        catch
        {
            await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition(
                "UPDATE gw.export_operations SET status = 'STARTED', unpack_started_at = NULL WHERE connection_id = @conn AND reference_number = @reference",
                new { conn = c.ConnectionId, reference }, tx)), CancellationToken.None);
            throw;
        }
    });

    private Task FinishAsync(ConnectionRef c, string reference, string status, int code, int? pages, int? count, bool? truncated, DateTimeOffset? lastPsd,
        DateTimeOffset? hwm, int issues, CancellationToken ct) =>
        gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition("""
            UPDATE gw.export_operations SET status = @status, status_code = @code, page_count = @pages, invoice_count = @count, is_truncated = @truncated,
              last_psd = @lastPsd, hwm = @hwm, issue_count = @issues, unpacked_at = CASE WHEN @status = 'UNPACKED' THEN now() END
            WHERE connection_id = @conn AND reference_number = @reference
            """, new { conn = c.ConnectionId, reference, status, code, pages, count, truncated, lastPsd, hwm, issues }, tx, cancellationToken: ct)), ct);

    private sealed record PagePayload(List<ExportedInvoice> Invoices, List<string> Issues);

    private async Task<(int Pages, int Invoices, int Issues)> UnpackAsync(GatewayCall call, string reference, OperationRow op, InvoiceExportPackage package, CancellationToken ct)
    {
        var c = call.Connection;
        var material = keys.Open(op.KeyRef, op.SealedKey, SealingKeyRing.Binding("export-key", c.TenantId, c.CompanyId, c.ConnectionId, reference));
        var (key, iv) = SplitKey(material);
        var crypto = await CryptoAsync(Environment(call.Context.Environment), ct);
        var http = httpFactory.CreateClient(DownloadClientName);
        var tmp = Path.Combine(Path.GetTempPath(), "ksef-export-" + Guid.NewGuid().ToString("N"));
        await using var archive = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        foreach (var part in (package.Parts ?? []).OrderBy(p => p.OrdinalNumber))
        {
            if (string.IsNullOrWhiteSpace(part.Url) || !Uri.TryCreate(part.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                throw new GatewayFault(424, "PACKAGE_PART_URL_INVALID", "Package part URL is missing or not HTTPS.");
            if (part.EncryptedPartSize > 512L * 1024 * 1024) throw new GatewayFault(424, "PACKAGE_PART_TOO_LARGE", "Package part exceeds the size limit.");
            using var req = new HttpRequestMessage(new HttpMethod(string.IsNullOrWhiteSpace(part.Method) ? "GET" : part.Method), url);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) throw GatewayFault.Unavailable("PACKAGE_PART_DOWNLOAD_FAILED", $"Part download failed (HTTP {(int)res.StatusCode}).", 60);
            var encrypted = await res.Content.ReadAsByteArrayAsync(ct);
            VerifyHash(encrypted, part.EncryptedPartHash, part.EncryptedPartSize, "ENCRYPTED");
            var decrypted = crypto.DecryptBytesWithAES256(encrypted, key, iv);
            VerifyHash(decrypted, part.PartHash, part.PartSize, "DECRYPTED");
            await archive.WriteAsync(decrypted, ct);
        }
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(material);
        await archive.FlushAsync(ct);

        await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM gw.export_pages WHERE connection_id = @conn AND reference_number = @reference", new { conn = c.ConnectionId, reference }, tx, cancellationToken: ct)), ct);
        var page = new List<ExportedInvoice>(PageSize);
        var pageIndex = 0;
        var invoices = 0;
        async Task FlushAsync(List<string> issues)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new PagePayload(page, issues));
            var sealedPage = keys.Seal(payload, SealingKeyRing.Binding("export-page", c.TenantId, c.CompanyId, c.ConnectionId, reference, pageIndex));
            var idx = pageIndex;
            await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO gw.export_pages (tenant_id, company_id, connection_id, reference_number, page_index, key_ref, sealed_payload)
                VALUES (@t, @c, @conn, @reference, @idx, @keyRef, @sealedPage)
                """, new { t = c.TenantId, c = c.CompanyId, conn = c.ConnectionId, reference, idx, keyRef = keys.ActiveKeyRef, sealedPage }, tx, cancellationToken: ct)), ct);
            pageIndex++;
            page.Clear();
        }
        var result = await ExportPackageReader.ReadAsync(archive, async inv =>
        {
            page.Add(new ExportedInvoice(inv.KsefNumber, Convert.ToBase64String(inv.Xml), inv.Sha256Hex, inv.PermanentStorageDate, inv.HashBase64));
            invoices++;
            if (page.Count == PageSize) await FlushAsync([]);
        }, PackageLimits.Default, ct);
        // The last page carries the package-level integrity issues (always written when there are issues, even without invoices).
        if (page.Count > 0 || result.Issues.Count > 0) await FlushAsync(result.Issues.Take(500).ToList());
        return (pageIndex, invoices, result.Issues.Count);
    }

    /// <summary>Part hashes are documented as Base64; when they decode to 32 bytes they are compared as SHA-256 (the hash the SDK uses for all
    /// file metadata). A mismatch fails closed.</summary>
    private static void VerifyHash(byte[] data, string? expectedBase64, long expectedSize, string which)
    {
        if (expectedSize > 0 && data.LongLength != expectedSize) throw new GatewayFault(424, "PACKAGE_PART_SIZE_MISMATCH", $"{which} part size does not match the package description.");
        if (string.IsNullOrWhiteSpace(expectedBase64)) return;
        byte[] expected;
        try { expected = Convert.FromBase64String(expectedBase64); } catch (FormatException) { return; }
        if (expected.Length != 32) return;
        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, System.Security.Cryptography.SHA256.HashData(data)))
            throw new GatewayFault(424, "PACKAGE_PART_HASH_MISMATCH", $"{which} part hash does not match the package description.");
    }

    public Task<ExportPartResponse> ExportPartAsync(GatewayCall call, string reference, int partIndex, CancellationToken ct) => SafeAsync(async () =>
    {
        var c = call.Connection;
        var op = await OperationAsync(c, reference, ct);
        if (op.Status != "UNPACKED") throw new GatewayFault(409, "EXPORT_NOT_READY", "Export is not unpacked yet.");
        var row = await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.QuerySingleOrDefaultAsync<(string KeyRef, byte[] Sealed)?>(new CommandDefinition(
            "SELECT key_ref, sealed_payload FROM gw.export_pages WHERE connection_id = @conn AND reference_number = @reference AND page_index = @partIndex",
            new { conn = c.ConnectionId, reference, partIndex }, tx, cancellationToken: ct)), ct)
            ?? throw new GatewayFault(404, "EXPORT_PART_NOT_FOUND", "Part index out of range.");
        var plain = keys.Open(row.KeyRef, row.Sealed, SealingKeyRing.Binding("export-page", c.TenantId, c.CompanyId, c.ConnectionId, reference, partIndex));
        var payload = JsonSerializer.Deserialize<PagePayload>(plain) ?? throw new GatewayFault(500, "EXPORT_PAGE_CORRUPT", "Export page is unreadable.");
        return new ExportPartResponse(partIndex, payload.Invoices, payload.Invoices.Select(i => i.KsefNumber).ToList(), payload.Issues);
    });

    // ------------------------------------------------------------------ write: online session send

    private sealed record SessionRow(string ReferenceNumber, string KeyRef, byte[] SealedKey);

    private static (string SystemCode, string SchemaVersion, string Value) FormCode(byte[] xml)
    {
        try
        {
            var doc = SafeXml.Load(xml);
            var kod = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Naglowek")?.Elements().FirstOrDefault(e => e.Name.LocalName == "KodFormularza");
            var system = kod?.Attribute("kodSystemowy")?.Value;
            var version = kod?.Attribute("wersjaSchemy")?.Value;
            var value = kod?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(system) || string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(value))
                throw GatewayFault.Invalid("XML_FORM_CODE_MISSING", "Invoice XML has no KodFormularza.");
            return (system, version, value);
        }
        catch (System.Xml.XmlException)
        {
            throw GatewayFault.Invalid("XML_INVALID", "Invoice XML is not well-formed.");
        }
    }

    public async Task<SubmitInvoiceResponse> SubmitAsync(GatewayCall call, SubmitInvoiceRequest r, byte[] xml, CancellationToken ct)
    {
        var c = call.Connection;
        var form = FormCode(xml);
        var sp = Environment(call.Context.Environment);

        // Everything before SendOnlineSessionInvoiceAsync registers nothing in KSeF: failures there are definite.
        string sessionRef; byte[] key, iv;
        var gate = _sessionLocks.GetOrAdd($"{c.TenantId:N}:{c.ConnectionId:N}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            (sessionRef, key, iv) = await SafeAsync(() => OpenOrReuseSessionAsync(call, sp, form, ct));
        }
        finally
        {
            gate.Release();
        }

        SendInvoiceRequest request;
        try
        {
            var crypto = await SafeAsync(() => CryptoAsync(sp, ct));
            var encrypted = crypto.EncryptBytesWithAES256(xml, key, iv);
            var plainMeta = crypto.GetMetaData(xml);
            var encryptedMeta = crypto.GetMetaData(encrypted);
            request = SendInvoiceOnlineSessionRequestBuilder.Create()
                .WithInvoiceHash(plainMeta.HashSHA, plainMeta.FileSize)
                .WithEncryptedDocumentHash(encryptedMeta.HashSHA, encryptedMeta.FileSize)
                .WithEncryptedDocumentContent(Convert.ToBase64String(encrypted))
                .WithOfflineMode(r.Offline)
                .Build();
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }

        // The send. From here on, only a response from KSeF, a refusal before transmission, or a definite HTTP refusal is a known outcome.
        try
        {
            var sent = await CallAsync(call, (client, token) => client.SendOnlineSessionInvoiceAsync(request, sessionRef, token, ct), ct);
            await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition(
                "UPDATE gw.write_sessions SET invoice_count = invoice_count + 1, last_used_at = now() WHERE connection_id = @conn AND reference_number = @sessionRef",
                new { conn = c.ConnectionId, sessionRef }, tx)), CancellationToken.None);
            if (string.IsNullOrWhiteSpace(sent?.ReferenceNumber)) throw GatewayFault.OutcomeUnknown("KSeF accepted the request without an element reference");
            return new SubmitInvoiceResponse("SENT", sessionRef, sent.ReferenceNumber, InvoiceInSessionStatusCodeResponse.AcceptedForProcessing, null);
        }
        catch (KsefRateLimitException e)
        {
            throw new GatewayFault(429, "KSEF_RATE_LIMITED", "KSeF rate limit reached; invoice not accepted.", true, e.RetryAfterSeconds ?? (int)Math.Ceiling(e.RecommendedDelay.TotalSeconds));
        }
        catch (KsefCircuitBreakerOpenException e)
        {
            throw GatewayFault.Unavailable("KSEF_CIRCUIT_OPEN", "KSeF calls are paused; invoice not sent.", e.RetryAfter is { } t ? (int)Math.Ceiling(t.TotalSeconds) : 30);
        }
        catch (KsefAuthenticationException e)
        {
            throw new GatewayFault(424, "KSEF_AUTH_FAILED", $"KSeF authentication failed (status {e.StatusCode}); invoice not sent.", false);
        }
        catch (KsefApiException e) when ((int)e.StatusCode is >= 400 and < 500)
        {
            // A 4xx response is a refusal of this request: nothing was registered and no element reference exists.
            return new SubmitInvoiceResponse("REJECTED", sessionRef, null, (int)e.StatusCode, Truncate(e.Message));
        }
        catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError)
        {
            throw GatewayFault.Unavailable("KSEF_UNREACHABLE", "KSeF could not be reached; invoice not sent.", 60);
        }
        catch (Exception e) when (e is KsefApiException or HttpRequestException or TaskCanceledException or TimeoutException or IOException)
        {
            log.LogWarning("Send for attempt {Attempt} ended with unknown outcome ({Type})", r.AttemptId, e.GetType().Name);
            throw GatewayFault.OutcomeUnknown(e.GetType().Name);
        }
    }

    private async Task<(string Reference, byte[] Key, byte[] Iv)> OpenOrReuseSessionAsync(GatewayCall call, IServiceProvider sp, (string SystemCode, string SchemaVersion, string Value) form,
        CancellationToken ct)
    {
        var c = call.Connection;
        var existing = await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.QuerySingleOrDefaultAsync<SessionRow>(new CommandDefinition("""
            SELECT reference_number, key_ref, sealed_key FROM gw.write_sessions
            WHERE connection_id = @conn AND environment = @env AND closed_at IS NULL AND form_system_code = @sys AND form_schema_version = @ver
              AND (valid_until IS NULL OR valid_until > now() + interval '10 minutes') AND last_used_at > now() - make_interval(secs => @idle)
            ORDER BY opened_at DESC LIMIT 1
            """, new { conn = c.ConnectionId, env = call.Context.Environment, sys = form.SystemCode, ver = form.SchemaVersion, idle = options.SessionIdleSeconds / 2 }, tx,
            cancellationToken: ct)), ct);
        if (existing is not null)
        {
            var (k, v) = SplitKey(keys.Open(existing.KeyRef, existing.SealedKey, SealingKeyRing.Binding("session-key", c.TenantId, c.CompanyId, c.ConnectionId, existing.ReferenceNumber)));
            return (existing.ReferenceNumber, k, v);
        }
        var crypto = await CryptoAsync(sp, ct);
        var encryption = crypto.GetEncryptionData();
        var open = OpenOnlineSessionRequestBuilder.Create()
            .WithFormCode(systemCode: form.SystemCode, schemaVersion: form.SchemaVersion, value: form.Value)
            .WithEncryption(encryption.EncryptionInfo.EncryptedSymmetricKey, encryption.EncryptionInfo.InitializationVector, encryption.EncryptionInfo.PublicKeyId)
            .Build();
        var opened = await CallAsync(call, (client, token) => client.OpenOnlineSessionAsync(open, token, cancellationToken: ct), ct);
        if (string.IsNullOrWhiteSpace(opened?.ReferenceNumber)) throw GatewayFault.Unavailable("KSEF_EMPTY_RESPONSE", "KSeF returned no session reference.");
        var material = KeyMaterial(encryption);
        var sealedKey = keys.Seal(material, SealingKeyRing.Binding("session-key", c.TenantId, c.CompanyId, c.ConnectionId, opened.ReferenceNumber));
        await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO gw.write_sessions (tenant_id, company_id, connection_id, connection_epoch, reference_number, environment, form_system_code, form_schema_version, key_ref,
              sealed_key, valid_until)
            VALUES (@t, @c, @conn, @epoch, @reference, @env, @sys, @ver, @keyRef, @sealedKey, @validUntil)
            """, new
        {
            t = c.TenantId, c = c.CompanyId, conn = c.ConnectionId, epoch = c.Epoch, reference = opened.ReferenceNumber, env = call.Context.Environment, sys = form.SystemCode,
            ver = form.SchemaVersion, keyRef = keys.ActiveKeyRef, sealedKey, validUntil = opened.ValidUntil == default ? (DateTimeOffset?)null : opened.ValidUntil,
        }, tx, cancellationToken: ct)), ct);
        var (key, iv) = SplitKey(material);
        return (opened.ReferenceNumber, key, iv);
    }

    private static string Truncate(string? s) => s is null ? "" : s.Length <= 500 ? s : s[..500];

    public Task<SubmissionStatusResponse> StatusAsync(GatewayCall call, SubmissionStatusRequest r, CancellationToken ct) => SafeAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(r.SessionReference) || string.IsNullOrWhiteSpace(r.ElementReference))
            return new SubmissionStatusResponse("UNKNOWN", null, "SESSION_OR_ELEMENT_REFERENCE_MISSING", null, null, null);
        SessionInvoice inv;
        try
        {
            inv = await CallAsync(call, (client, token) => client.GetSessionInvoiceAsync(r.SessionReference, r.ElementReference, token, ct), ct);
        }
        catch (KsefApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return new SubmissionStatusResponse("UNKNOWN", 404, "ELEMENT_NOT_FOUND", null, null, null);
        }
        var code = inv.Status?.Code ?? 0;
        var status = KsefStatusMapping.SessionInvoiceStatus(code);
        var description = Truncate(string.Join(" | ", new[] { inv.Status?.Description }.Concat(inv.Status?.Details ?? []).Where(s => !string.IsNullOrWhiteSpace(s))));
        string? upo = null;
        if (status == "ACCEPTED" && !string.IsNullOrWhiteSpace(inv.KsefNumber))
        {
            try
            {
                var upoXml = await CallAsync(call, (client, token) => client.GetSessionInvoiceUpoByKsefNumberAsync(r.SessionReference, inv.KsefNumber, token, ct), ct);
                if (!string.IsNullOrWhiteSpace(upoXml)) upo = Convert.ToBase64String(Encoding.UTF8.GetBytes(upoXml));
            }
            catch (KsefApiException e)
            {
                log.LogInformation("UPO not yet available for element {Element} (HTTP {Status})", r.ElementReference, (int)e.StatusCode);
            }
        }
        if (status == "ACCEPTED" && string.IsNullOrWhiteSpace(inv.KsefNumber)) status = "UNKNOWN";
        return new SubmissionStatusResponse(status, code, description, inv.KsefNumber, inv.AcquisitionDate, upo);
    });

    public Task<LookupByHashResponse> LookupByHashAsync(GatewayCall call, LookupByHashRequest r, CancellationToken ct) => SafeAsync(async () =>
    {
        byte[] hash;
        try { hash = Convert.FromHexString(r.XmlSha256Hex); } catch (FormatException) { throw GatewayFault.Invalid("HASH_INVALID", "Hash must be hex SHA-256."); }
        if (hash.Length != 32) throw GatewayFault.Invalid("HASH_INVALID", "Hash must be hex SHA-256.");
        var wanted = Convert.ToBase64String(hash);
        var filters = new InvoiceQueryFilters
        {
            SubjectType = InvoiceSubjectType.Subject1,
            DateRange = new DateRange { DateType = DateType.Issue, From = r.IssuedFrom, To = r.IssuedTo },
        };
        for (var pageNo = 0; pageNo < 50; pageNo++)
        {
            var page = await CallAsync(call, (client, token) => client.QueryInvoiceMetadataAsync(filters, token, pageNo, PageSize, SortOrder.Asc, ct), ct);
            var hit = page.Invoices?.FirstOrDefault(i => string.Equals(i.InvoiceHash, wanted, StringComparison.Ordinal));
            if (hit is not null) return new LookupByHashResponse(true, true, hit.KsefNumber, null);
            if (page.IsTruncated) return new LookupByHashResponse(false, false, null, "RESULT_TRUNCATED");
            if (!page.HasMore) return new LookupByHashResponse(false, true, null, "NOT_IN_ISSUE_DATE_WINDOW");
        }
        return new LookupByHashResponse(false, false, null, "PAGE_LIMIT_REACHED");
    });

    public Task CloseSessionAsync(GatewayCall call, string sessionReference, CancellationToken ct) => SafeAsync(async () =>
    {
        var c = call.Connection;
        string? error = null;
        try
        {
            await CallAsync(call, async (client, token) => { await client.CloseOnlineSessionAsync(sessionReference, token, ct); return 0; }, ct);
        }
        catch (KsefApiException e)
        {
            error = "HTTP_" + (int)e.StatusCode;
        }
        await gw.InScopeAsync(c.TenantId, c.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition(
            "UPDATE gw.write_sessions SET closed_at = now(), close_error = @error WHERE connection_id = @conn AND reference_number = @sessionReference",
            new { conn = c.ConnectionId, sessionReference, error }, tx, cancellationToken: ct)), ct);
        return 0;
    });

    public void Dispose()
    {
        foreach (var env in _environments.Values.Where(v => v.IsValueCreated)) env.Value.Dispose();
        foreach (var l in _authLocks.Values) l.Dispose();
        foreach (var l in _sessionLocks.Values) l.Dispose();
    }
}
