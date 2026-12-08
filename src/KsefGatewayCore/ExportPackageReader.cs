using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.KsefGateway;

public sealed record PackageLimits(long MaxDecompressedBytes, int MaxEntries, int MaxXmlBytes, int MaxMetadataBytes)
{
    public static readonly PackageLimits Default = new(2L * 1024 * 1024 * 1024, 200_000, 16 * 1024 * 1024, 256 * 1024 * 1024);
}

public sealed record PackageInvoice(string KsefNumber, byte[] Xml, string Sha256Hex, string HashBase64, DateTimeOffset? PermanentStorageDate);

public sealed record PackageReadResult(int XmlEntries, int MetadataInvoices, int Paired, IReadOnlyList<string> Issues);

/// <summary>
/// Reads a decrypted KSeF export package (tar.gz: invoice XML files plus <c>_metadata.json</c>). XML files are paired with metadata by content
/// hash — metadata <c>invoiceHash</c> is the Base64 SHA-256 of the invoice XML (the same definition the SDK uses for FileMetadata.HashSHA) —
/// so pairing does not depend on file naming. Anything that cannot be paired is reported as an issue (coverage becomes incomplete), never
/// guessed. Two streaming passes over a seekable archive keep memory bounded; size and entry limits guard against decompression bombs.
/// </summary>
public static class ExportPackageReader
{
    public const string MetadataEntryName = "_metadata.json";

    private sealed record MetaEntry(string KsefNumber, string HashBase64, DateTimeOffset? PermanentStorageDate);

    public static async Task<PackageReadResult> ReadAsync(Stream archive, Func<PackageInvoice, Task> onInvoice, PackageLimits limits, CancellationToken ct)
    {
        if (!archive.CanSeek) throw new ArgumentException("Archive stream must be seekable.", nameof(archive));
        var issues = new List<string>();

        // Pass 1: metadata.
        var meta = new List<MetaEntry>();
        var xmlEntries = 0;
        await ForEachEntryAsync(archive, limits, issues, async (name, entry) =>
        {
            if (string.Equals(name, MetadataEntryName, StringComparison.OrdinalIgnoreCase))
            {
                if (entry.Length > limits.MaxMetadataBytes) throw new GatewayFault(502, "PACKAGE_METADATA_TOO_LARGE", "Package metadata exceeds the size limit.");
                using var doc = await JsonDocument.ParseAsync(entry.DataStream!, default, ct);
                meta.AddRange(ParseMetadata(doc.RootElement, issues));
            }
            else if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) xmlEntries++;
        }, ct);

        var byHash = meta.GroupBy(m => m.HashBase64, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var dup in byHash.Where(kv => kv.Value.Count > 1)) issues.Add("METADATA_DUPLICATE_HASH:" + string.Join(',', dup.Value.Select(v => v.KsefNumber)));

        // Pass 2: invoices.
        var paired = 0;
        var matched = new HashSet<string>(StringComparer.Ordinal);
        await ForEachEntryAsync(archive, limits, issues, async (name, entry) =>
        {
            if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return;
            if (entry.Length > limits.MaxXmlBytes) { issues.Add("XML_TOO_LARGE:" + name); return; }
            var xml = new byte[entry.Length];
            await entry.DataStream!.ReadExactlyAsync(xml, ct);
            var b64 = Hashing.Sha256Base64(xml);
            if (!byHash.TryGetValue(b64, out var candidates)) { issues.Add("XML_WITHOUT_METADATA:" + name); return; }
            if (candidates.Count != 1) return; // reported above
            if (!matched.Add(b64)) { issues.Add("XML_DUPLICATE_CONTENT:" + name); return; }
            paired++;
            await onInvoice(new PackageInvoice(candidates[0].KsefNumber, xml, Hashing.Sha256Hex(xml), b64, candidates[0].PermanentStorageDate));
        }, ct);

        foreach (var m in meta.Where(m => !matched.Contains(m.HashBase64) && byHash[m.HashBase64].Count == 1)) issues.Add("METADATA_WITHOUT_XML:" + m.KsefNumber);
        return new PackageReadResult(xmlEntries, meta.Count, paired, issues);
    }

    private static async Task ForEachEntryAsync(Stream archive, PackageLimits limits, List<string> issues, Func<string, TarEntry, Task> visit, CancellationToken ct)
    {
        archive.Position = 0;
        await using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        await using var bounded = new BoundedReadStream(gzip, limits.MaxDecompressedBytes);
        await using var tar = new TarReader(bounded, leaveOpen: true);
        var count = 0;
        TarEntry? entry;
        while ((entry = await tar.GetNextEntryAsync(copyData: false, ct)) is not null)
        {
            if (++count > limits.MaxEntries) throw new GatewayFault(502, "PACKAGE_TOO_MANY_ENTRIES", "Package exceeds the entry limit.");
            if (entry.EntryType is TarEntryType.Directory) continue;
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                if (!issues.Contains("UNEXPECTED_ENTRY_TYPE:" + entry.EntryType)) issues.Add("UNEXPECTED_ENTRY_TYPE:" + entry.EntryType);
                continue;
            }
            // Only the file name is used; directory components and path traversal never reach the file system (nothing is extracted to disk).
            var name = entry.Name.Replace('\\', '/');
            name = name[(name.LastIndexOf('/') + 1)..];
            if (entry.DataStream is null) continue;
            await visit(name, entry);
        }
    }

    private static IEnumerable<MetaEntry> ParseMetadata(JsonElement root, List<string> issues)
    {
        if (!TryGet(root, "invoices", out var invoices) || invoices.ValueKind != JsonValueKind.Array)
        {
            issues.Add("METADATA_INVOICES_MISSING");
            yield break;
        }
        foreach (var inv in invoices.EnumerateArray())
        {
            string? ksef = TryGet(inv, "ksefNumber", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            string? hash = TryGet(inv, "invoiceHash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            DateTimeOffset? psd = TryGet(inv, "permanentStorageDate", out var p) && p.ValueKind == JsonValueKind.String && p.TryGetDateTimeOffset(out var d) ? d : null;
            if (string.IsNullOrWhiteSpace(ksef) || string.IsNullOrWhiteSpace(hash)) { issues.Add("METADATA_ENTRY_INCOMPLETE"); continue; }
            yield return new MetaEntry(ksef.Trim(), hash.Trim(), psd);
        }
    }

    private static bool TryGet(JsonElement e, string name, out JsonElement value)
    {
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default;
        return false;
    }

    /// <summary>Fails once more than <c>limit</c> bytes were read (decompression-bomb guard).</summary>
    private sealed class BoundedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Count(int n)
        {
            _read += n;
            if (_read > limit) throw new GatewayFault(502, "PACKAGE_TOO_LARGE", "Decompressed package exceeds the size limit.");
            return n;
        }
    }
}
