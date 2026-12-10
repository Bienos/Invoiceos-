namespace InvoiceOS.Application.Common;

/// <summary>Adapter mode. DEMO adapters are synthetic and labelled; they are never substituted for LIVE silently.</summary>
public enum AdapterMode
{
    Disabled = 0,
    Demo = 1,
    Test = 2,
    Live = 3,
}

/// <summary>Raw blob storage backend (bytes are already encrypted when they reach it).</summary>
/// <summary>Optional capability of a blob store: enumerate stored keys (post-restore consistency check, runbook §3).</summary>
public interface IBlobListing
{
    /// <summary>Keys under <paramref name="prefix"/>, including leftover temporary uploads (reported separately by the check).</summary>
    IAsyncEnumerable<string> ListKeysAsync(string prefix, CancellationToken ct);
}

public interface IBlobStore
{
    Task PutAsync(string key, Stream content, CancellationToken ct);
    Task<Stream> OpenReadAsync(string key, CancellationToken ct);
    Task<bool> ExistsAsync(string key, CancellationToken ct);
    /// <summary>Removes a blob (retention expiry, erasure after offboarding). Idempotent: deleting a missing key is not an error.
    /// Callers must have removed or tombstoned every reference first; the store itself does not check references.</summary>
    Task DeleteAsync(string key, CancellationToken ct);
    string Name { get; }
}

/// <summary>Wraps/unwraps tenant data keys with a master key held outside the database (KMS in AWS, key file locally).</summary>
public interface IMasterKeyProvider
{
    string MasterKeyRef { get; }
    bool IsProductionGrade { get; }
    Task<byte[]> WrapAsync(ReadOnlyMemory<byte> dataKey, string context, CancellationToken ct);
    Task<byte[]> UnwrapAsync(ReadOnlyMemory<byte> wrappedKey, string masterKeyRef, string context, CancellationToken ct);
}
