using System.Security.Cryptography;
using InvoiceOS.Domain.Common;
using InvoiceOS.Infrastructure.Features.Billing;
using KSeF.Client.Api.Services;
using KSeF.Client.DI;
using Xunit;

namespace InvoiceOS.IntegrationTests.Billing;

/// <summary>KOD I links built by InvoiceOS must be byte-identical to the official MF client's (KSeF.Client, vendored and pinned), for both MF
/// environments, across random hashes (base64url edge cases) and dates. DEMO never produces an MF link.</summary>
public sealed class VerificationLinkConformanceTests
{
    [Fact]
    public void Matches_the_official_client_for_test_and_production()
    {
        var sdkTest = new VerificationLinkService(new KSeFClientOptions { BaseUrl = KsefEnvironmentsUris.TEST, BaseQRUrl = KsefQREnvironmentsUris.TEST });
        var sdkProd = new VerificationLinkService(new KSeFClientOptions { BaseUrl = KsefEnvironmentsUris.PROD, BaseQRUrl = KsefQREnvironmentsUris.PROD });
        Assert.Equal(KsefQREnvironmentsUris.TEST, VerificationLinks.TestHost);
        Assert.Equal(KsefQREnvironmentsUris.PROD, VerificationLinks.ProdHost);
        var rng = new Random(20261208);
        for (var i = 0; i < 500; i++)
        {
            var hash = RandomNumberGenerator.GetBytes(32);
            if (i == 0) Array.Fill(hash, (byte)0xFB); // '+'/'/' heavy alphabet
            var nip = Nip.Synthetic(1000 + i);
            var date = new DateOnly(2026, 1, 1).AddDays(rng.Next(0, 730));
            var b64 = Convert.ToBase64String(hash);
            Assert.Equal(sdkTest.BuildInvoiceVerificationUrl(nip, date.ToDateTime(TimeOnly.MinValue), b64), VerificationLinks.InvoiceUrl("TEST", nip, date, hash));
            Assert.Equal(sdkProd.BuildInvoiceVerificationUrl(nip, date.ToDateTime(TimeOnly.MinValue), b64), VerificationLinks.InvoiceUrl("PROD", nip, date, hash));
        }
        Assert.Null(VerificationLinks.InvoiceUrl("DEMO", Nip.Synthetic(1), new DateOnly(2026, 12, 1), new byte[32]));
    }
}
