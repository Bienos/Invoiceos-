using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InvoiceOS.Domain.Common;
using InvoiceOS.KsefContracts;
using InvoiceOS.KsefGateway;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace InvoiceOS.UnitTests.Gateways;

public sealed class SealingKeyRingTests
{
    private static string Key() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void Round_trips_and_binds_ciphertext_to_its_context()
    {
        var ring = new SealingKeyRing(new Dictionary<string, string> { ["k1"] = Key() }, "k1");
        var binding = SealingKeyRing.Binding("credential", Guid.Empty, "KSEF_WRITE");
        var sealedData = ring.Seal("sekret-syntetyczny"u8, binding);
        Assert.Equal("sekret-syntetyczny", Encoding.UTF8.GetString(ring.Open("k1", sealedData, binding)));
        // Same ciphertext presented for another connection/purpose does not open.
        Assert.Equal("SEALED_DATA_INVALID", Assert.Throws<GatewayFault>(() => ring.Open("k1", sealedData, SealingKeyRing.Binding("credential", Guid.Empty, "KSEF_READ"))).Code);
        // Any bit flip is detected.
        var tampered = (byte[])sealedData.Clone();
        tampered[^1] ^= 1;
        Assert.Equal("SEALED_DATA_INVALID", Assert.Throws<GatewayFault>(() => ring.Open("k1", tampered, binding)).Code);
        // Two seals of the same plaintext differ (fresh nonce).
        Assert.NotEqual(sealedData, ring.Seal("sekret-syntetyczny"u8, binding));
    }

    [Fact]
    public void Rotation_keeps_old_ciphertext_readable_and_unknown_keys_fail()
    {
        var k1 = Key();
        var old = new SealingKeyRing(new Dictionary<string, string> { ["k1"] = k1 }, "k1");
        var binding = SealingKeyRing.Binding("export-page", "ref", 0);
        var sealedData = old.Seal("dane"u8, binding);
        var rotated = new SealingKeyRing(new Dictionary<string, string> { ["k1"] = k1, ["k2"] = Key() }, "k2");
        Assert.Equal("k2", rotated.ActiveKeyRef);
        Assert.Equal("dane", Encoding.UTF8.GetString(rotated.Open("k1", sealedData, binding)));
        Assert.Equal("SEALING_KEY_UNAVAILABLE", Assert.Throws<GatewayFault>(() => rotated.Open("k9", sealedData, binding)).Code);
        Assert.Equal("SEALED_DATA_INVALID", Assert.Throws<GatewayFault>(() => rotated.Open("k2", sealedData, binding)).Code);
    }
}

public sealed class GatewayOptionsTests
{
    private static GatewayHostOptions Bind(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Gateway").Get<GatewayHostOptions>()!;

    private static Dictionary<string, string?> Valid() => new()
    {
        ["Gateway:Database"] = "Host=localhost;Database=x",
        ["Gateway:SimulatorDatabase"] = "Host=localhost;Database=x",
        ["Gateway:HmacSecret"] = new string('s', 40),
        ["Gateway:CredentialKeys:k1"] = Convert.ToBase64String(new byte[32]),
        ["Gateway:ActiveCredentialKeyRef"] = "k1",
    };

    [Fact]
    public void Allowed_environments_are_exactly_what_is_configured()
    {
        var v = Valid();
        v["Gateway:AllowedEnvironments:0"] = "DEMO";
        var o = Bind(v);
        o.Validate(GatewayKind.Write);
        Assert.Equal(["DEMO"], o.AllowedEnvironments);
        Assert.False(o.Allows("TEST"));
        Assert.False(o.Allows("PROD"));
        Assert.False(o.ReleaseAllowsProductionSends);
    }

    [Fact]
    public void Missing_or_invalid_settings_fail_closed()
    {
        Assert.Throws<InvalidOperationException>(() => Bind(Valid()).Validate(GatewayKind.Read)); // no environments listed
        var v = Valid();
        v["Gateway:AllowedEnvironments:0"] = "STAGING";
        Assert.Throws<InvalidOperationException>(() => Bind(v).Validate(GatewayKind.Read));
        v["Gateway:AllowedEnvironments:0"] = "TEST";
        v["Gateway:HmacSecret"] = "short";
        Assert.Throws<InvalidOperationException>(() => Bind(v).Validate(GatewayKind.Read));
        v["Gateway:HmacSecret"] = new string('s', 40);
        v["Gateway:CredentialKeys:k1"] = Convert.ToBase64String(new byte[16]);
        Assert.Throws<InvalidOperationException>(() => Bind(v).Validate(GatewayKind.Read));
        v["Gateway:CredentialKeys:k1"] = Convert.ToBase64String(new byte[32]);
        v["Gateway:ReleaseAllowsProductionSends"] = "true";
        Assert.Throws<InvalidOperationException>(() => Bind(v).Validate(GatewayKind.Read)); // a write-only setting on the read gateway
        Bind(v).Validate(GatewayKind.Write);
        v["Gateway:AllowedEnvironments:0"] = "DEMO";
        v["Gateway:SimulatorDatabase"] = null;
        Assert.Throws<InvalidOperationException>(() => Bind(v).Validate(GatewayKind.Write));
    }
}

public sealed class AdapterRouterTests
{
    private static (AdapterRouter Router, ServiceProvider Sp) Router(params string[] envs)
    {
        var options = new GatewayHostOptions { AllowedEnvironments = envs };
        var sc = new ServiceCollection();
        sc.AddSingleton(new DemoKsefSimulator(new ScopedDb(Npgsql.NpgsqlDataSource.Create("Host=localhost;Database=unused"), "sim"), TimeProvider.System));
        var sp = sc.BuildServiceProvider();
        return (new AdapterRouter(options, sp), sp);
    }

    private static string Refusal(Action a) => Assert.Throws<GatewayFault>(a).Code;

    [Fact]
    public void Simulator_serves_only_demo_companies_and_environments_must_be_enabled()
    {
        var (router, sp) = Router("DEMO");
        using (sp)
        {
            Assert.IsType<DemoKsefSimulator>(router.For(new ConnectionContext("DEMO", "1234563218", "DEMO", IsDemo: true)));
            // A real company is never routed to the simulator, and a demo company never reaches an MF environment.
            Assert.Equal("DEMO_ENVIRONMENT_MISMATCH", Refusal(() => router.For(new ConnectionContext("DEMO", "1234563218", "DEMO", IsDemo: false))));
            // Environments not enabled in this deployment are refused before any adapter is chosen.
            Assert.Equal("ENVIRONMENT_NOT_ENABLED_IN_DEPLOYMENT", Refusal(() => router.For(new ConnectionContext("TEST", "1234563218", "KSEF_TOKEN", IsDemo: false))));
            Assert.Equal("ENVIRONMENT_NOT_ENABLED_IN_DEPLOYMENT", Refusal(() => router.For(new ConnectionContext("PROD", "1234563218", "KSEF_TOKEN", IsDemo: false))));
        }
        var (both, sp2) = Router("DEMO", "TEST");
        using (sp2)
            Assert.Equal("DEMO_ENVIRONMENT_MISMATCH", Refusal(() => both.For(new ConnectionContext("TEST", "1234563218", "KSEF_TOKEN", IsDemo: true))));
    }

    [Theory]
    [InlineData(100, "PROCESSING")]
    [InlineData(150, "PROCESSING")]
    [InlineData(200, "ACCEPTED")]
    [InlineData(440, "UNKNOWN")] // duplicate → resolve by hash, never resend
    [InlineData(500, "UNKNOWN")]
    [InlineData(410, "REJECTED")]
    [InlineData(450, "REJECTED")]
    [InlineData(999, "REJECTED")]
    [InlineData(0, "UNKNOWN")]
    public void Session_invoice_status_codes_map_conservatively(int code, string expected) =>
        Assert.Equal(expected, KsefStatusMapping.SessionInvoiceStatus(code));
}

public sealed class ExportPackageReaderTests
{
    private static byte[] Xml(string number) => Encoding.UTF8.GetBytes($"<Faktura><Numer>{number}</Numer><Uwagi>DEMO</Uwagi></Faktura>");

    private static MemoryStream Package(IEnumerable<(string Name, byte[] Data)> entries, Action<TarWriter>? extra = null)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) });
            extra?.Invoke(tar);
        }
        ms.Position = 0;
        return ms;
    }

    private static byte[] Metadata(params (string Ksef, byte[] Xml)[] invoices) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        invoices = invoices.Select(i => new { ksefNumber = i.Ksef, invoiceHash = Hashing.Sha256Base64(i.Xml), permanentStorageDate = "2026-11-30T10:00:00+00:00" }),
    });

    [Fact]
    public async Task Pairs_invoices_by_content_hash_and_reports_every_inconsistency()
    {
        var a = Xml("FV/1"); var b = Xml("FV/2"); var orphan = Xml("FV/3"); var missing = Xml("FV/4");
        using var pkg = Package([
            ("_metadata.json", Metadata(("DEMO-A", a), ("DEMO-B", b), ("DEMO-MISSING", missing))),
            // File names are irrelevant to pairing (and directory components are ignored).
            ("dir/../nested/whatever.xml", a),
            ("DEMO-A.xml", b),
            ("orphan.xml", orphan),
            ("copy-of-a.xml", a),
        ]);
        var got = new List<PackageInvoice>();
        var r = await ExportPackageReader.ReadAsync(pkg, i => { got.Add(i); return Task.CompletedTask; }, PackageLimits.Default, CancellationToken.None);

        Assert.Equal(4, r.XmlEntries);
        Assert.Equal(3, r.MetadataInvoices);
        Assert.Equal(2, r.Paired);
        Assert.Equal(["DEMO-A", "DEMO-B"], got.Select(i => i.KsefNumber).Order().ToArray());
        Assert.Equal(Hashing.Sha256Hex(a), got.Single(i => i.KsefNumber == "DEMO-A").Sha256Hex);
        Assert.Equal(DateTimeOffset.Parse("2026-11-30T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture), got[0].PermanentStorageDate);
        Assert.Contains("XML_WITHOUT_METADATA:orphan.xml", r.Issues);
        Assert.Contains("XML_DUPLICATE_CONTENT:copy-of-a.xml", r.Issues);
        Assert.Contains("METADATA_WITHOUT_XML:DEMO-MISSING", r.Issues);
    }

    [Fact]
    public async Task Ambiguous_metadata_and_oversized_entries_are_not_imported()
    {
        var a = Xml("FV/1");
        using var pkg = Package([
            ("_metadata.json", Metadata(("DEMO-1", a), ("DEMO-2", a))),
            ("a.xml", a),
        ]);
        var count = 0;
        var r = await ExportPackageReader.ReadAsync(pkg, _ => { count++; return Task.CompletedTask; }, PackageLimits.Default, CancellationToken.None);
        Assert.Equal(0, count);
        Assert.Contains(r.Issues, i => i.StartsWith("METADATA_DUPLICATE_HASH:", StringComparison.Ordinal));

        using var big = Package([("_metadata.json", Metadata(("DEMO-1", a))), ("a.xml", a)]);
        r = await ExportPackageReader.ReadAsync(big, _ => { count++; return Task.CompletedTask; }, PackageLimits.Default with { MaxXmlBytes = 8 }, CancellationToken.None);
        Assert.Equal(0, count);
        Assert.Contains("XML_TOO_LARGE:a.xml", r.Issues);
    }

    [Fact]
    public async Task Decompression_and_entry_limits_stop_hostile_packages()
    {
        var a = Xml("FV/1");
        using var pkg = Package([("_metadata.json", Metadata(("DEMO-1", a))), ("a.xml", a), ("b.xml", a)]);
        var f = await Assert.ThrowsAsync<GatewayFault>(() => ExportPackageReader.ReadAsync(pkg, _ => Task.CompletedTask,
            PackageLimits.Default with { MaxEntries = 2 }, CancellationToken.None));
        Assert.Equal("PACKAGE_TOO_MANY_ENTRIES", f.Code);

        using var bomb = Package([("_metadata.json", Metadata(("DEMO-1", a))), ("zeros.xml", new byte[4 * 1024 * 1024])]);
        await Assert.ThrowsAnyAsync<Exception>(() => ExportPackageReader.ReadAsync(bomb, _ => Task.CompletedTask,
            PackageLimits.Default with { MaxDecompressedBytes = 64 * 1024 }, CancellationToken.None));

        using var missingMeta = Package([("a.xml", a)]);
        var r = await ExportPackageReader.ReadAsync(missingMeta, _ => Task.CompletedTask, PackageLimits.Default, CancellationToken.None);
        Assert.Equal(0, r.Paired);
        Assert.Contains("XML_WITHOUT_METADATA:a.xml", r.Issues);
    }

    [Fact]
    public async Task Links_and_other_entry_types_are_ignored_and_reported()
    {
        using var pkg = Package([], tar => tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link.xml") { LinkName = "/etc/passwd" }));
        var r = await ExportPackageReader.ReadAsync(pkg, _ => Task.CompletedTask, PackageLimits.Default, CancellationToken.None);
        Assert.Contains("UNEXPECTED_ENTRY_TYPE:SymbolicLink", r.Issues);
        Assert.Equal(0, r.XmlEntries);
    }
}
