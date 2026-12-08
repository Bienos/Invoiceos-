using System.IO.Compression;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Imports;

public sealed record ZipLimits(int MaxEntries = 10_000, long MaxEntryBytes = 20 * 1024 * 1024, long MaxTotalBytes = 1024L * 1024 * 1024, double MaxCompressionRatio = 200);

public sealed record ZipEntryContent(string Name, byte[] Content);

/// <summary>Bounded ZIP extraction: rejects path traversal/absolute names, nested archives are not expanded, entry count, per-entry
/// size, total size and compression ratio are bounded. Sizes are enforced while streaming, not trusted from headers.</summary>
public static class ZipGuard
{
    public static IEnumerable<ZipEntryContent> Extract(Stream zipStream, ZipLimits? limits = null)
    {
        limits ??= new ZipLimits();
        using var archive = OpenArchive(zipStream);
        if (archive.Entries.Count > limits.MaxEntries) throw new DomainException("ZIP_TOO_MANY_ENTRIES", "Archive exceeds the entry limit.");
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // directory
            ValidateName(entry.FullName);
            if (entry.Length > limits.MaxEntryBytes) throw new DomainException("ZIP_ENTRY_TOO_LARGE", "Archive entry exceeds the size limit.");
            if (entry.CompressedLength > 0 && (double)entry.Length / entry.CompressedLength > limits.MaxCompressionRatio)
                throw new DomainException("ZIP_RATIO_EXCEEDED", "Archive entry compression ratio exceeds the limit.");
            using var s = entry.Open();
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            long entryBytes = 0;
            int read;
            while ((read = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                entryBytes += read;
                total += read;
                if (entryBytes > limits.MaxEntryBytes) throw new DomainException("ZIP_ENTRY_TOO_LARGE", "Archive entry exceeds the size limit.");
                if (total > limits.MaxTotalBytes) throw new DomainException("ZIP_TOTAL_TOO_LARGE", "Archive exceeds the total size limit.");
                if (entry.CompressedLength > 0 && (double)entryBytes / entry.CompressedLength > limits.MaxCompressionRatio)
                    throw new DomainException("ZIP_RATIO_EXCEEDED", "Archive entry compression ratio exceeds the limit.");
                ms.Write(buffer, 0, read);
            }
            yield return new ZipEntryContent(entry.FullName, ms.ToArray());
        }
    }

    private static ZipArchive OpenArchive(Stream s)
    {
        try { return new ZipArchive(s, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException) { throw new DomainException("ZIP_INVALID", "Archive is not a valid ZIP file."); }
    }

    public static void ValidateName(string name)
    {
        if (name.Length > 255 || name.Contains("..", StringComparison.Ordinal) || name.StartsWith('/') || name.StartsWith('\\') ||
            name.Contains(':', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal))
        {
            throw new DomainException("ZIP_UNSAFE_PATH", "Archive contains an unsafe entry path.");
        }
    }
}
