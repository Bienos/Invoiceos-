using System.Security.Cryptography;
using System.Xml.Linq;
using InvoiceOS.Api.Security;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace InvoiceOS.IntegrationTests.Support;

/// <summary>Data Protection key elements are envelope-encrypted with the master key; a wrong master key or tampering fails closed.</summary>
public sealed class KeyRingEncryptionTests
{
    private static readonly XElement Key = XElement.Parse("<key id=\"1\"><descriptor><masterKey><value>c3ludGhldGljLWtleS1tYXRlcmlhbA==</value></masterKey></descriptor></key>");

    private static IServiceProvider With(IMasterKeyProvider p) => new ServiceCollection().AddSingleton(p).BuildServiceProvider();

    [Fact]
    public void Round_trips_without_plaintext_and_rejects_other_master_key_or_tampering()
    {
        var master = new LocalMasterKeyProvider(RandomNumberGenerator.GetBytes(32), "local:kr");
        var info = new MasterKeyXmlEncryptor(master).Encrypt(Key);
        var stored = info.EncryptedElement.ToString();
        Assert.DoesNotContain("c3ludGhldGljLWtleS1tYXRlcmlhbA", stored, StringComparison.Ordinal);
        Assert.Equal(typeof(MasterKeyXmlDecryptor), info.DecryptorType);

        Assert.True(XNode.DeepEquals(Key, new MasterKeyXmlDecryptor(With(master)).Decrypt(info.EncryptedElement)));

        var other = new LocalMasterKeyProvider(RandomNumberGenerator.GetBytes(32), "local:kr");
        Assert.ThrowsAny<CryptographicException>(() => new MasterKeyXmlDecryptor(With(other)).Decrypt(info.EncryptedElement));

        var tampered = new XElement(info.EncryptedElement);
        var payload = Convert.FromBase64String(tampered.Element("payload")!.Value);
        payload[^1] ^= 1;
        tampered.Element("payload")!.Value = Convert.ToBase64String(payload);
        Assert.ThrowsAny<CryptographicException>(() => new MasterKeyXmlDecryptor(With(master)).Decrypt(tampered));
    }
}
