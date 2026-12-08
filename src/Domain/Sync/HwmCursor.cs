using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Sync;

/// <summary>KSeF subject types for invoice export (Podmiot1 = seller, Podmiot2 = buyer, Podmiot3, authorized subject).</summary>
public enum KsefSubjectType { Subject1 = 1, Subject2 = 2, Subject3 = 3, SubjectAuthorized = 4 }

/// <summary>Outcome of one completed export package, as reported by KSeF status (pinned semantics from
/// ksef-api/pobieranie-faktur/przyrostowe-pobieranie-faktur.md @ 5e35900a).</summary>
public sealed record ExportPackageOutcome(bool IsTruncated, DateTimeOffset? LastPermanentStorageDate, DateTimeOffset? PermanentStorageHwmDate, int InvoiceCount);

public sealed record SyncWindow(KsefSubjectType SubjectType, DateTimeOffset From, DateTimeOffset? To, bool RestrictToHwm);

/// <summary>
/// Per (connection, subject type) continuation point. Windows are adjacent: the next window starts exactly where the previous one
/// ended (LastPermanentStorageDate when truncated, otherwise PermanentStorageHwmDate). The cursor is only advanced after every
/// document of the package and its metadata is durably persisted — callers enforce this by committing the cursor in the same
/// transaction as the last batch (with a fencing-token check). Overlaps are deduplicated by KSeF number.
/// </summary>
public sealed record HwmCursor(KsefSubjectType SubjectType, DateTimeOffset ContinuationPoint, DateTimeOffset? LastHwm, long Version)
{
    public const string SemanticsVersion = "KSEF-HWM-2025-11-21";

    /// <summary>Minimum interval between exports per subject type recommended by MF (15 minutes).</summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(15);

    /// <summary>Continuous sync window: DateRange.To omitted, RestrictToPermanentStorageHwmDate = true (recommended mode).</summary>
    public SyncWindow NextWindow() => new(SubjectType, ContinuationPoint, null, true);

    public HwmCursor Advance(ExportPackageOutcome outcome)
    {
        DateTimeOffset next;
        if (outcome.IsTruncated)
        {
            next = outcome.LastPermanentStorageDate
                ?? throw new DomainException("HWM_TRUNCATED_WITHOUT_LAST_DATE", "Truncated package without LastPermanentStorageDate cannot be continued safely.");
        }
        else if (outcome.PermanentStorageHwmDate is { } hwm)
        {
            next = hwm;
        }
        else
        {
            // No HWM returned: do not move the cursor (fail safe — next run repeats the same window, duplicates are removed).
            return this with { Version = Version + 1 };
        }
        if (next < ContinuationPoint)
            throw new DomainException("HWM_REGRESSION", "Continuation point would move backwards; refusing to advance.");
        return new HwmCursor(SubjectType, next, outcome.PermanentStorageHwmDate ?? LastHwm, Version + 1);
    }

    /// <summary>Freshness for coverage reporting: everything ≤ LastHwm is complete per KSeF guarantee; beyond it is potentially incomplete.</summary>
    public DateTimeOffset? CompleteUpTo => LastHwm;
}

/// <summary>Bounded exponential backoff with full jitter that honours Retry-After (never shorter than the server asks).</summary>
public static class Backoff
{
    public static TimeSpan Next(int attempt, TimeSpan? retryAfter, Random rng, TimeSpan? cap = null)
    {
        var max = cap ?? TimeSpan.FromMinutes(30);
        var exp = TimeSpan.FromSeconds(Math.Min(max.TotalSeconds, Math.Pow(2, Math.Clamp(attempt, 0, 16)) * 2));
        var jittered = TimeSpan.FromMilliseconds(rng.NextDouble() * exp.TotalMilliseconds);
        if (retryAfter is { } ra && ra > jittered) jittered = ra;
        return jittered > max && retryAfter is null ? max : jittered;
    }
}
