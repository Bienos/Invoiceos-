using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Dapper;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Database;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Options;

namespace InvoiceOS.Api.Security;

/// <summary>
/// Data Protection (session cookies, antiforgery) with a shared, durable key ring: keys live in PostgreSQL so every API instance and
/// every restart can read cookies issued by the others, and each key is encrypted with the platform master key before it is stored.
/// Key generation, rotation (90 days) and revocation stay with ASP.NET Core's key manager.
/// </summary>
public static class DataProtectionSetup
{
    /// <summary>Fixed application discriminator: instances with different content roots must still share protected payloads.</summary>
    public const string ApplicationName = "invoiceos-api";

    public static IServiceCollection AddInvoiceOsDataProtection(this IServiceCollection services)
    {
        services.AddDataProtection().SetApplicationName(ApplicationName);
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(sp => new ConfigureOptions<KeyManagementOptions>(o =>
        {
            o.XmlRepository = new PostgresXmlRepository(sp.GetRequiredService<Db>());
            o.XmlEncryptor = new MasterKeyXmlEncryptor(sp.GetRequiredService<IMasterKeyProvider>());
        }));
        return services;
    }
}

/// <summary>
/// Emergency revocation of every Data Protection key (runbook §5.1, gap OPS-2): all session cookies and antiforgery tokens become
/// unreadable, so every user must sign in again. The revocation is appended to the key ring with its reason (no rows are deleted) and a
/// new key is created at once. Other running API instances cache the ring: restart them afterwards so they stop accepting old cookies.
/// Run as <c>InvoiceOS.Api --revoke-dataprotection-keys "reason"</c> with the API's configuration.
/// </summary>
public static class DataProtectionMaintenance
{
    public const string RevokeCommand = "--revoke-dataprotection-keys";

    public static Guid RevokeAll(IServiceProvider services, string reason, TimeProvider time)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500) throw new ArgumentException("A reason (1-500 characters) is required.", nameof(reason));
        var keys = services.GetRequiredService<IKeyManager>();
        var now = time.GetUtcNow();
        keys.RevokeAllKeys(now, reason.Trim());
        var lifetime = services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.NewKeyLifetime;
        return keys.CreateNewKey(now, now + lifetime).KeyId;
    }
}

/// <summary>Append-only key ring storage. The key manager calls this synchronously and rarely (startup, refresh about once a day, rotation).</summary>
public sealed class PostgresXmlRepository(Db db) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements() =>
        db.RunSystemAsync(async (c, tx) =>
        {
            var rows = await c.QueryAsync<string>(new CommandDefinition("SELECT xml FROM app.dataprotection_keys ORDER BY created_at, id", transaction: tx));
            return (IReadOnlyCollection<XElement>)rows.Select(x => XElement.Parse(x)).ToList();
        }).GetAwaiter().GetResult();

    public void StoreElement(XElement element, string friendlyName) =>
        db.RunSystemAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO app.dataprotection_keys (id, friendly_name, xml) VALUES (@id, @name, @xml)",
            new { id = Guid.CreateVersion7(), name = friendlyName, xml = element.ToString(SaveOptions.DisableFormatting) }, tx))).GetAwaiter().GetResult();
}

/// <summary>Envelope encryption of a key element: random 256-bit data key (AES-GCM over the element), data key wrapped by the master key.</summary>
public sealed class MasterKeyXmlEncryptor(IMasterKeyProvider master) : IXmlEncryptor
{
    internal static readonly XName ElementName = "invoiceosEncryptedKey";
    internal const string Context = "invoiceos-dataprotection-key|v1";

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        var plain = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        var dataKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var cipher = new byte[plain.Length];
            using (var gcm = new AesGcm(dataKey, 16)) gcm.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(Context));
            var wrapped = master.WrapAsync(dataKey, Context, CancellationToken.None).GetAwaiter().GetResult();
            var element = new XElement(ElementName,
                new XAttribute("version", "1"),
                new XAttribute("masterKeyRef", master.MasterKeyRef),
                new XElement("wrappedKey", Convert.ToBase64String(wrapped)),
                new XElement("payload", Convert.ToBase64String([.. nonce, .. tag, .. cipher])));
            return new EncryptedXmlInfo(element, typeof(MasterKeyXmlDecryptor));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}

/// <summary>Created by the Data Protection activator (constructor with <see cref="IServiceProvider"/>) when the key ring is loaded.</summary>
public sealed class MasterKeyXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement)
    {
        ArgumentNullException.ThrowIfNull(encryptedElement);
        if (encryptedElement.Name != MasterKeyXmlEncryptor.ElementName || (string?)encryptedElement.Attribute("version") != "1")
            throw new CryptographicException("Unsupported encrypted key element.");
        var masterRef = (string?)encryptedElement.Attribute("masterKeyRef") ?? throw new CryptographicException("Encrypted key has no master key reference.");
        var wrapped = Convert.FromBase64String((string?)encryptedElement.Element("wrappedKey") ?? throw new CryptographicException("Encrypted key has no wrapped data key."));
        var payload = Convert.FromBase64String((string?)encryptedElement.Element("payload") ?? throw new CryptographicException("Encrypted key has no payload."));
        if (payload.Length < 28) throw new CryptographicException("Encrypted key payload is truncated.");
        var master = services.GetRequiredService<IMasterKeyProvider>();
        var dataKey = master.UnwrapAsync(wrapped, masterRef, MasterKeyXmlEncryptor.Context, CancellationToken.None).GetAwaiter().GetResult();
        var plain = new byte[payload.Length - 28];
        try
        {
            using (var gcm = new AesGcm(dataKey, 16))
                gcm.Decrypt(payload.AsSpan(0, 12), payload.AsSpan(28), payload.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(MasterKeyXmlEncryptor.Context));
            return XElement.Parse(Encoding.UTF8.GetString(plain));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}
