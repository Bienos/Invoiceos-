using System.Security.Cryptography;
using InvoiceOS.Application.Common;

namespace InvoiceOS.Infrastructure.Storage;

/// <summary>
/// Master-key rotation (runbook §5.2, gap OPS-3): new wraps always use the current provider; unwrap also accepts keys recorded under a
/// retired master key reference (decrypt-only). The worker re-wraps tenant data keys onto the current reference
/// (<see cref="MasterKeyRewrapper"/>); a retired provider may be removed from configuration only after no row references it.
/// </summary>
public sealed class MasterKeyRing : IMasterKeyProvider
{
    private readonly IMasterKeyProvider _current;
    private readonly IReadOnlyDictionary<string, IMasterKeyProvider> _retired;

    public MasterKeyRing(IMasterKeyProvider current, IEnumerable<IMasterKeyProvider> retired)
    {
        _current = current;
        var map = new Dictionary<string, IMasterKeyProvider>(StringComparer.Ordinal);
        foreach (var r in retired)
        {
            if (r.MasterKeyRef == current.MasterKeyRef) throw new InvalidOperationException($"Retired master key {r.MasterKeyRef} is also the current key.");
            if (!map.TryAdd(r.MasterKeyRef, r)) throw new InvalidOperationException($"Retired master key {r.MasterKeyRef} is configured twice.");
        }
        _retired = map;
    }

    public string MasterKeyRef => _current.MasterKeyRef;
    public bool IsProductionGrade => _current.IsProductionGrade && _retired.Values.All(r => r.IsProductionGrade);
    public IReadOnlyCollection<string> RetiredRefs => _retired.Keys.ToList();

    public Task<byte[]> WrapAsync(ReadOnlyMemory<byte> dataKey, string context, CancellationToken ct) => _current.WrapAsync(dataKey, context, ct);

    public Task<byte[]> UnwrapAsync(ReadOnlyMemory<byte> wrappedKey, string masterKeyRef, string context, CancellationToken ct)
    {
        if (string.Equals(masterKeyRef, _current.MasterKeyRef, StringComparison.Ordinal)) return _current.UnwrapAsync(wrappedKey, masterKeyRef, context, ct);
        if (_retired.TryGetValue(masterKeyRef, out var r)) return r.UnwrapAsync(wrappedKey, masterKeyRef, context, ct);
        throw new CryptographicException("Wrapped key belongs to an unknown master key.");
    }
}
