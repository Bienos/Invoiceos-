using InvoiceOS.Domain.Common;
using InvoiceOS.Infrastructure.Database;
using Xunit;

namespace InvoiceOS.IntegrationTests.Support;

/// <summary>Regression: content hashes in audit details must never be mistaken for identifiers (previously a SHA-256 with ten consecutive
/// digits made invoice validation fail at random), while bare NIP/IBAN-like values are still refused.</summary>
public sealed class AuditDetailsTests
{
    [Fact]
    public void Hashes_and_ids_pass_bare_identifiers_do_not()
    {
        AuditDetails.EnsureSafe("""{"version":2,"sha":"0b1c2a1234567890ffee00112233445566778899aabbccddeeff001122334455"}""");
        AuditDetails.EnsureSafe("""{"sha":"1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef"}""");
        AuditDetails.EnsureSafe("""{"attempt":"01a256bb-ea0c-720d-9065-dc1b1fe443fc","count":1234567}""");
        Assert.Throws<InvalidOperationException>(() => AuditDetails.EnsureSafe($$"""{"nip":"{{Nip.Synthetic(42)}}"}"""));
        Assert.Throws<InvalidOperationException>(() => AuditDetails.EnsureSafe("""{"note":"konto PL61109010140000071219812874"}"""));
        Assert.Throws<InvalidOperationException>(() => AuditDetails.EnsureSafe("""{"account":"61109010140000071219812874"}"""));
    }
}
