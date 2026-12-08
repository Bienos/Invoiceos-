using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Dapper;
using InvoiceOS.KsefContracts;

namespace InvoiceOS.KsefGateway;

/// <summary>Decrypted credential, held only in gateway memory for the duration of one KSeF call.</summary>
public sealed class KsefCredential : IDisposable
{
    public required CredentialType Type { get; init; }
    public string? Token { get; init; }
    public X509Certificate2? Certificate { get; init; }

    public void Dispose() => Certificate?.Dispose();
}

/// <summary>Validates and seals KSeF credentials (KSeF token or PKCS#12 certificate with private key). The database stores only the sealed
/// form; the sealing key lives in the gateway's secret configuration. Secrets are never logged or returned.</summary>
public sealed class CredentialVault(SealingKeyRing keys, GatewayDb db, TimeProvider time)
{
    private sealed record Stored(CredentialType Type, string SecretBase64, string? Password);

    private static string Binding(ConnectionRef c, string purpose) => SealingKeyRing.Binding("credential", c.TenantId, c.CompanyId, c.ConnectionId, purpose);

    public async Task<StoreCredentialResponse> StoreAsync(StoreCredentialRequest r, string expectedPurpose, CancellationToken ct)
    {
        if (r.Purpose != expectedPurpose) throw GatewayFault.Invalid("PURPOSE_MISMATCH", "Credential purpose does not match this gateway.");
        byte[] secret;
        try { secret = Convert.FromBase64String(r.SecretBase64 ?? ""); }
        catch (FormatException) { throw GatewayFault.Invalid("CREDENTIAL_INVALID", "Credential is not valid base64."); }
        if (secret.Length is 0 or > 64 * 1024) throw GatewayFault.Invalid("CREDENTIAL_INVALID", "Credential size is out of range.");

        string fingerprint;
        DateTimeOffset? expiresAt = null;
        switch (r.Type)
        {
            case CredentialType.KsefToken:
                var token = System.Text.Encoding.UTF8.GetString(secret).Trim();
                if (token.Length is < 16 or > 4096 || token.Any(char.IsControl)) throw GatewayFault.Invalid("CREDENTIAL_INVALID", "KSeF token format is invalid.");
                // The fingerprint identifies the token for audit without revealing it.
                fingerprint = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..16];
                break;
            case CredentialType.CertificatePkcs12:
                using (var cert = LoadPkcs12(secret, r.Password))
                {
                    if (!cert.HasPrivateKey) throw GatewayFault.Invalid("CERTIFICATE_NO_PRIVATE_KEY", "Certificate has no private key.");
                    var now = time.GetUtcNow();
                    if (cert.NotAfter.ToUniversalTime() <= now.UtcDateTime) throw GatewayFault.Invalid("CERTIFICATE_EXPIRED", "Certificate has expired.");
                    if (cert.NotBefore.ToUniversalTime() > now.UtcDateTime) throw GatewayFault.Invalid("CERTIFICATE_NOT_YET_VALID", "Certificate is not yet valid.");
                    fingerprint = "x509-sha256:" + cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
                    expiresAt = new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                }
                break;
            default:
                throw GatewayFault.Invalid("CREDENTIAL_TYPE_INVALID", "Unsupported credential type.");
        }

        var plain = JsonSerializer.SerializeToUtf8Bytes(new Stored(r.Type, r.SecretBase64!, r.Password));
        try
        {
            var sealedBytes = keys.Seal(plain, Binding(r.Connection, r.Purpose));
            await db.StoreCredentialAsync(r.Connection, r.Purpose, keys.ActiveKeyRef, sealedBytes, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(secret);
        }
        return new StoreCredentialResponse(fingerprint, expiresAt);
    }

    /// <summary>Loads the credential after the database re-checked connection state, epoch, expiry and kill switches.</summary>
    public async Task<KsefCredential> LoadAsync(ConnectionRef c, string purpose, CancellationToken ct)
    {
        var (keyRef, ciphertext) = await db.GetCredentialAsync(c, purpose, ct);
        var plain = keys.Open(keyRef, ciphertext, Binding(c, purpose));
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(plain) ?? throw new GatewayFault(500, "CREDENTIAL_CORRUPT", "Stored credential is unreadable.");
            var secret = Convert.FromBase64String(stored.SecretBase64);
            try
            {
                return stored.Type switch
                {
                    CredentialType.KsefToken => new KsefCredential { Type = stored.Type, Token = System.Text.Encoding.UTF8.GetString(secret).Trim() },
                    CredentialType.CertificatePkcs12 => new KsefCredential { Type = stored.Type, Certificate = LoadPkcs12(secret, stored.Password) },
                    _ => throw new GatewayFault(500, "CREDENTIAL_CORRUPT", "Stored credential type is unknown."),
                };
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static X509Certificate2 LoadPkcs12(byte[] data, string? password)
    {
        try
        {
            // EphemeralKeySet keeps the private key out of the OS key store.
            return X509CertificateLoader.LoadPkcs12(data, password, X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (CryptographicException)
        {
            throw GatewayFault.Invalid("CERTIFICATE_INVALID", "PKCS#12 could not be opened (format or password).");
        }
    }
}

/// <summary>Dapper type handlers for the gateway process (timestamptz ↔ DateTimeOffset in UTC, date ↔ DateOnly).</summary>
public static class GatewayDapper
{
    private static int _done;

    public static void Ensure()
    {
        if (Interlocked.Exchange(ref _done, 1) == 1) return;
        // Gateway queries map snake_case columns onto records. Set here explicitly: a gateway runs as its own process and must not depend
        // on the API/Worker infrastructure having configured Dapper (in tests they share a process, which once hid this).
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        SqlMapper.AddTypeHandler(new DateTimeOffsetHandler());
        SqlMapper.AddTypeHandler(new NullableDateTimeOffsetHandler());
        SqlMapper.AddTypeHandler(new DateOnlyHandler());
        SqlMapper.AddTypeHandler(new NullableDateOnlyHandler());
    }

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
        public override void SetValue(IDbDataParameter parameter, DateTimeOffset? value) => parameter.Value = value.HasValue ? value.Value.ToUniversalTime() : DBNull.Value;
    }

    private sealed class DateOnlyHandler : SqlMapper.TypeHandler<DateOnly>
    {
        public override DateOnly Parse(object value) => value switch
        {
            DateOnly d => d,
            DateTime dt => DateOnly.FromDateTime(dt),
            _ => DateOnly.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture),
        };

        public override void SetValue(IDbDataParameter parameter, DateOnly value) { parameter.DbType = DbType.Date; parameter.Value = value; }
    }

    private sealed class NullableDateOnlyHandler : SqlMapper.TypeHandler<DateOnly?>
    {
        private static readonly DateOnlyHandler Inner = new();
        public override DateOnly? Parse(object value) => value is null or DBNull ? null : Inner.Parse(value);
        public override void SetValue(IDbDataParameter parameter, DateOnly? value) { parameter.DbType = DbType.Date; parameter.Value = value.HasValue ? value.Value : DBNull.Value; }
    }
}
