using System.Security.Cryptography;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using InvoiceOS.Application.Common;

namespace InvoiceOS.Infrastructure.Storage;

/// <summary>
/// Production master key provider: tenant data keys are wrapped and unwrapped by AWS KMS (symmetric customer-managed key). The key
/// material never leaves KMS. The wrapping context (tenant / purpose string) is bound as KMS encryption context, so a wrapped key is
/// only unwrappable for the context it was created for, and every unwrap is visible in CloudTrail with that context.
/// MasterKeyRef is "aws-kms:" + the configured key id (ARN recommended); unwrap refuses blobs recorded for another key.
/// Credentials come from the default AWS SDK chain (ECS task role in the reference deployment), never from configuration.
/// NOT VERIFIED against AWS from the development environment (no AWS access authorized); covered by tests with a fake client.
/// </summary>
public sealed class AwsKmsMasterKeyProvider(IAmazonKeyManagementService kms, string keyId) : IMasterKeyProvider
{
    private const string ContextKey = "invoiceos:context";
    public const string RefPrefix = "aws-kms:";

    public string MasterKeyRef { get; } = RefPrefix + (string.IsNullOrWhiteSpace(keyId) ? throw new ArgumentException("KMS key id required.", nameof(keyId)) : keyId);
    public bool IsProductionGrade => true;

    public async Task<byte[]> WrapAsync(ReadOnlyMemory<byte> dataKey, string context, CancellationToken ct)
    {
        using var plain = new MemoryStream(dataKey.ToArray(), writable: false);
        var res = await kms.EncryptAsync(new EncryptRequest
        {
            KeyId = keyId,
            Plaintext = plain,
            EncryptionContext = new Dictionary<string, string> { [ContextKey] = context },
            EncryptionAlgorithm = EncryptionAlgorithmSpec.SYMMETRIC_DEFAULT,
        }, ct).ConfigureAwait(false);
        return res.CiphertextBlob.ToArray();
    }

    public async Task<byte[]> UnwrapAsync(ReadOnlyMemory<byte> wrappedKey, string masterKeyRef, string context, CancellationToken ct)
    {
        if (!string.Equals(masterKeyRef, MasterKeyRef, StringComparison.Ordinal))
            throw new CryptographicException("Wrapped key belongs to a different master key.");
        using var blob = new MemoryStream(wrappedKey.ToArray(), writable: false);
        try
        {
            var res = await kms.DecryptAsync(new DecryptRequest
            {
                KeyId = keyId, // pins the key: KMS refuses a ciphertext produced under any other key
                CiphertextBlob = blob,
                EncryptionContext = new Dictionary<string, string> { [ContextKey] = context },
                EncryptionAlgorithm = EncryptionAlgorithmSpec.SYMMETRIC_DEFAULT,
            }, ct).ConfigureAwait(false);
            return res.Plaintext.ToArray();
        }
        catch (InvalidCiphertextException e)
        {
            throw new CryptographicException("KMS refused the wrapped key (wrong key or context, or tampered blob).", e);
        }
        catch (IncorrectKeyException e)
        {
            throw new CryptographicException("KMS refused the wrapped key (wrong key or context, or tampered blob).", e);
        }
    }
}
