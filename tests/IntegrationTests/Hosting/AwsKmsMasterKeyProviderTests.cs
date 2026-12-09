using System.Security.Cryptography;
using System.Text;
using Amazon;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using InvoiceOS.Infrastructure.Storage;
using Xunit;

namespace InvoiceOS.IntegrationTests.Hosting;

/// <summary>
/// The KMS provider against an in-memory stand-in for KMS (no AWS call is made: explicit dummy credentials, only Encrypt/Decrypt are
/// overridden). The stand-in enforces what KMS enforces: the ciphertext is bound to the key and to the exact encryption context.
/// </summary>
public class AwsKmsMasterKeyProviderTests
{
    private sealed class FakeKms() : AmazonKeyManagementServiceClient(new BasicAWSCredentials("dummy", "dummy"), RegionEndpoint.EUCentral1)
    {
        private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
        public List<Dictionary<string, string>> Contexts { get; } = [];

        private byte[] Key(string id) => _keys.TryGetValue(id, out var k) ? k : _keys[id] = RandomNumberGenerator.GetBytes(32);
        private static byte[] Aad(string keyId, Dictionary<string, string> ctx) =>
            Encoding.UTF8.GetBytes(keyId + "|" + string.Join(";", ctx.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value)));

        public override Task<EncryptResponse> EncryptAsync(EncryptRequest request, CancellationToken cancellationToken = default)
        {
            Contexts.Add(request.EncryptionContext);
            var plain = request.Plaintext.ToArray();
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using (var gcm = new AesGcm(Key(request.KeyId), 16)) gcm.Encrypt(nonce, plain, cipher, tag, Aad(request.KeyId, request.EncryptionContext));
            var idBytes = Encoding.UTF8.GetBytes(request.KeyId);
            var blob = new[] { (byte)idBytes.Length }.Concat(idBytes).Concat(nonce).Concat(tag).Concat(cipher).ToArray();
            return Task.FromResult(new EncryptResponse { CiphertextBlob = new MemoryStream(blob), KeyId = request.KeyId });
        }

        public override Task<DecryptResponse> DecryptAsync(DecryptRequest request, CancellationToken cancellationToken = default)
        {
            var b = request.CiphertextBlob.ToArray();
            var idLen = b[0];
            var blobKey = Encoding.UTF8.GetString(b, 1, idLen);
            if (request.KeyId is not null && request.KeyId != blobKey) throw new IncorrectKeyException("wrong key");
            var rest = b.AsSpan(1 + idLen);
            var plain = new byte[rest.Length - 28];
            try
            {
                using var gcm = new AesGcm(Key(blobKey), 16);
                gcm.Decrypt(rest[..12], rest[28..], rest[12..28], plain, Aad(blobKey, request.EncryptionContext));
            }
            catch (AuthenticationTagMismatchException) { throw new InvalidCiphertextException("invalid"); }
            return Task.FromResult(new DecryptResponse { Plaintext = new MemoryStream(plain), KeyId = blobKey });
        }
    }

    [Fact]
    public async Task Wraps_through_kms_bound_to_key_and_context()
    {
        var ct = TestContext.Current.CancellationToken;
        using var kms = new FakeKms();
        var arn = "arn:aws:kms:eu-central-1:000000000000:key/00000000-0000-0000-0000-000000000001";
        var p = new AwsKmsMasterKeyProvider(kms, arn);
        Assert.True(p.IsProductionGrade);
        Assert.Equal("aws-kms:" + arn, p.MasterKeyRef);

        var dataKey = RandomNumberGenerator.GetBytes(32);
        var wrapped = await p.WrapAsync(dataKey, "invoiceos-tenant-key|t1", ct);
        Assert.Equal(dataKey, await p.UnwrapAsync(wrapped, p.MasterKeyRef, "invoiceos-tenant-key|t1", ct));
        Assert.Equal("invoiceos-tenant-key|t1", kms.Contexts.Single()["invoiceos:context"]);

        // Another tenant's context, a tampered blob, a different key or a foreign master key reference: all refused.
        await Assert.ThrowsAsync<CryptographicException>(() => p.UnwrapAsync(wrapped, p.MasterKeyRef, "invoiceos-tenant-key|t2", ct));
        var tampered = wrapped.ToArray();
        tampered[^1] ^= 1;
        await Assert.ThrowsAsync<CryptographicException>(() => p.UnwrapAsync(tampered, p.MasterKeyRef, "invoiceos-tenant-key|t1", ct));
        var other = new AwsKmsMasterKeyProvider(kms, arn.Replace("0001", "0002", StringComparison.Ordinal));
        await Assert.ThrowsAsync<CryptographicException>(() => other.UnwrapAsync(wrapped, other.MasterKeyRef, "invoiceos-tenant-key|t1", ct));
        await Assert.ThrowsAsync<CryptographicException>(() => p.UnwrapAsync(wrapped, "local:v1", "invoiceos-tenant-key|t1", ct));
    }
}
