using System.Globalization;
using System.Text.RegularExpressions;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Billing;

public enum SeriesReset { Never = 0, Yearly = 1, Monthly = 2 }

/// <summary>Numbering series format, e.g. "FV/{YYYY}/{MM}/{SEQ:4}". Sequence allocation happens atomically in the database
/// (row lock on the series counter) inside the same transaction that persists the number; the format itself is pure.</summary>
public sealed partial record NumberSeriesFormat(string Pattern, SeriesReset Reset)
{
    [GeneratedRegex(@"\{(YYYY|YY|MM|SEQ(?::(\d))?)\}", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Token();

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Pattern) || Pattern.Length > 100) throw new DomainException("SERIES_PATTERN_INVALID", "Pattern required (≤100 chars).");
        if (!Pattern.Contains("{SEQ", StringComparison.Ordinal)) throw new DomainException("SERIES_PATTERN_INVALID", "Pattern must contain {SEQ}.");
        if (Reset == SeriesReset.Monthly && !(Pattern.Contains("{MM}", StringComparison.Ordinal) && (Pattern.Contains("{YYYY}", StringComparison.Ordinal) || Pattern.Contains("{YY}", StringComparison.Ordinal))))
            throw new DomainException("SERIES_PATTERN_AMBIGUOUS", "Monthly reset requires {YYYY|YY} and {MM} so numbers stay unique.");
        if (Reset == SeriesReset.Yearly && !(Pattern.Contains("{YYYY}", StringComparison.Ordinal) || Pattern.Contains("{YY}", StringComparison.Ordinal)))
            throw new DomainException("SERIES_PATTERN_AMBIGUOUS", "Yearly reset requires {YYYY} or {YY} so numbers stay unique.");
        var stripped = Token().Replace(Pattern, "");
        if (stripped.Contains('{', StringComparison.Ordinal) || stripped.Contains('}', StringComparison.Ordinal)) throw new DomainException("SERIES_PATTERN_INVALID", "Unknown token in pattern.");
    }

    public string PeriodKey(DateOnly issueDate) => Reset switch
    {
        SeriesReset.Yearly => issueDate.Year.ToString(CultureInfo.InvariantCulture),
        SeriesReset.Monthly => issueDate.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        _ => "ALL",
    };

    public string Format(long sequence, DateOnly issueDate)
    {
        if (sequence < 1) throw new DomainException("SERIES_SEQUENCE_INVALID", "Sequence must be positive.");
        return Token().Replace(Pattern, m => m.Groups[1].Value switch
        {
            "YYYY" => issueDate.Year.ToString("0000", CultureInfo.InvariantCulture),
            "YY" => (issueDate.Year % 100).ToString("00", CultureInfo.InvariantCulture),
            "MM" => issueDate.Month.ToString("00", CultureInfo.InvariantCulture),
            _ => m.Groups[2].Success ? sequence.ToString(new string('0', int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture) : sequence.ToString(CultureInfo.InvariantCulture),
        });
    }
}

public enum RecurrenceFrequency { Monthly = 1, Quarterly = 2, Yearly = 3 }

/// <summary>Recurring billing schedule. Each occurrence has a deterministic idempotency key (schedule id + period) so re-running the
/// scheduler can never create a duplicate draft.</summary>
public sealed record RecurringSchedule(Guid Id, RecurrenceFrequency Frequency, int DayOfMonth, DateOnly StartDate, DateOnly? EndDate)
{
    public IEnumerable<DateOnly> OccurrencesUpTo(DateOnly asOf)
    {
        if (DayOfMonth is < 1 or > 28) throw new DomainException("SCHEDULE_DAY_INVALID", "Day of month must be 1–28 to exist in every month.");
        var step = Frequency switch { RecurrenceFrequency.Monthly => 1, RecurrenceFrequency.Quarterly => 3, _ => 12 };
        var d = new DateOnly(StartDate.Year, StartDate.Month, DayOfMonth);
        if (d < StartDate) d = d.AddMonths(step);
        while (d <= asOf && (EndDate is null || d <= EndDate))
        {
            yield return d;
            d = d.AddMonths(step);
        }
    }

    public string OccurrenceKey(DateOnly occurrence) => $"recurring:{Id:N}:{occurrence:yyyy-MM-dd}";
}

public enum SubmissionState
{
    Draft = 0,
    Validated = 1,
    Approved = 2,
    Queued = 3,
    Submitting = 4,
    SubmittedUnknown = 5,   // request sent, outcome unknown (timeout/connection loss) — must be reconciled, never blindly resent
    Submitted = 6,          // KSeF accepted the request and returned a reference number; processing pending
    Accepted = 7,           // KSeF number assigned (+UPO)
    Rejected = 8,           // KSeF rejected with status code
    ReconcileRequired = 9,  // automated reconciliation exhausted — human must decide
    Cancelled = 10,         // only before any external send
}

/// <summary>Allowed transitions of an invoice version's submission lifecycle. Corrections never mutate an accepted invoice.</summary>
public static class SubmissionStateMachine
{
    private static readonly Dictionary<SubmissionState, SubmissionState[]> Allowed = new()
    {
        [SubmissionState.Draft] = [SubmissionState.Validated, SubmissionState.Cancelled],
        [SubmissionState.Validated] = [SubmissionState.Approved, SubmissionState.Draft, SubmissionState.Cancelled],
        [SubmissionState.Approved] = [SubmissionState.Queued, SubmissionState.Draft, SubmissionState.Cancelled],
        [SubmissionState.Queued] = [SubmissionState.Submitting, SubmissionState.Cancelled],
        [SubmissionState.Submitting] = [SubmissionState.Submitted, SubmissionState.SubmittedUnknown, SubmissionState.Rejected, SubmissionState.Queued],
        [SubmissionState.SubmittedUnknown] = [SubmissionState.Submitted, SubmissionState.Accepted, SubmissionState.Rejected, SubmissionState.ReconcileRequired, SubmissionState.Queued],
        [SubmissionState.Submitted] = [SubmissionState.Accepted, SubmissionState.Rejected, SubmissionState.ReconcileRequired],
        [SubmissionState.ReconcileRequired] = [SubmissionState.Accepted, SubmissionState.Rejected, SubmissionState.Queued],
        [SubmissionState.Accepted] = [],
        [SubmissionState.Rejected] = [SubmissionState.Draft],
        [SubmissionState.Cancelled] = [],
    };

    public static bool CanTransition(SubmissionState from, SubmissionState to) => Allowed.TryGetValue(from, out var t) && t.Contains(to);

    public static void EnsureTransition(SubmissionState from, SubmissionState to)
    {
        if (!CanTransition(from, to)) throw new DomainException("SUBMISSION_TRANSITION_INVALID", $"Transition {from} → {to} is not allowed.");
    }

    /// <summary>Re-queueing from SubmittedUnknown/ReconcileRequired is only allowed when the gateway has positively established that
    /// KSeF has no record of the document hash (reconciliation evidence), never on timeout alone.</summary>
    public static bool MayResend(SubmissionState state, bool reconciliationProvedAbsent) =>
        state is SubmissionState.Queued || (state is SubmissionState.SubmittedUnknown or SubmissionState.ReconcileRequired && reconciliationProvedAbsent);
}

public enum IssuanceMode
{
    Online = 0,
    Offline24 = 1,       // art. 106nda — taxpayer's choice; send by next business day after issue date
    OfflineUnavailability = 2, // art. 106nh — announced KSeF unavailability; next business day after it ends
    Emergency = 3,       // art. 106nf — announced failure; 7 business days after it ends (resets on new announcement)
}

public sealed record OutageDeclaration(Guid Id, IssuanceMode Mode, DateOnly StartDate, DateOnly? EndDate, string OfficialReference, bool Total);

public sealed record OfflineDeadline(DateOnly? Deadline, string Basis, bool SubmissionObligationLifted);

/// <summary>
/// Offline submission deadlines per MF documentation "Tryby offline" (ksef-api/tryby-offline.md @ 5e35900a, dated 10.07.2025):
/// offline24 → next business day after issue date; offline (unavailability) → next business day after end of unavailability;
/// emergency → 7 business days after end of failure; a failure announced during an offline24/offline period shifts the deadline to
/// 7 business days after the last announced failure ends; announced total failure lifts the obligation.
/// Status: REQUIRES LEGAL VERIFICATION before LIVE use (rule OFFLINE-DEADLINES-2026.1, docs/TAX_RULES.md).
/// </summary>
public static class OfflineDeadlineCalculator
{
    public const string RuleVersion = "OFFLINE-DEADLINES-2026.1";

    public static OfflineDeadline Compute(IssuanceMode mode, DateOnly issueDate, IReadOnlyList<OutageDeclaration> declarations, PolishBusinessCalendar calendar)
    {
        if (mode == IssuanceMode.Online) return new OfflineDeadline(null, "ONLINE", false);
        var relevant = declarations.Where(d => d.EndDate is null || d.EndDate >= issueDate).ToList();
        if (relevant.Any(d => d.Total && d.Mode == IssuanceMode.Emergency))
            return new OfflineDeadline(null, "TOTAL_FAILURE_OBLIGATION_LIFTED", true);

        DateOnly baseline;
        string basis;
        switch (mode)
        {
            case IssuanceMode.Offline24:
                baseline = calendar.NextBusinessDayAfter(issueDate);
                basis = "OFFLINE24_NEXT_BUSINESS_DAY";
                break;
            case IssuanceMode.OfflineUnavailability:
                var unav = relevant.Where(d => d.Mode == IssuanceMode.OfflineUnavailability && d.StartDate <= issueDate).OrderByDescending(d => d.StartDate).FirstOrDefault()
                    ?? throw new DomainException("OFFLINE_DECLARATION_REQUIRED", "Offline (unavailability) mode requires a declared KSeF unavailability covering the issue date.");
                if (unav.EndDate is null) return new OfflineDeadline(null, "UNAVAILABILITY_ONGOING", false);
                baseline = calendar.NextBusinessDayAfter(unav.EndDate.Value);
                basis = "UNAVAILABILITY_END_NEXT_BUSINESS_DAY";
                break;
            case IssuanceMode.Emergency:
                var fail = relevant.Where(d => d.Mode == IssuanceMode.Emergency && d.StartDate <= issueDate).OrderByDescending(d => d.StartDate).FirstOrDefault()
                    ?? throw new DomainException("OFFLINE_DECLARATION_REQUIRED", "Emergency mode requires a declared KSeF failure covering the issue date.");
                if (fail.EndDate is null) return new OfflineDeadline(null, "FAILURE_ONGOING", false);
                baseline = calendar.AddBusinessDays(fail.EndDate.Value, 7);
                basis = "FAILURE_END_PLUS_7_BUSINESS_DAYS";
                break;
            default:
                throw new DomainException("OFFLINE_MODE_INVALID", "Unknown issuance mode.");
        }

        // A failure announced while the submission period is still running moves the deadline to 7 business days after that
        // failure ends (and resets again for each subsequent announcement).
        var current = baseline;
        var applied = new HashSet<Guid>();
        while (true)
        {
            var next = relevant
                .Where(f => f.Mode == IssuanceMode.Emergency && !f.Total && !applied.Contains(f.Id) && f.StartDate > issueDate && f.StartDate <= current)
                .OrderBy(f => f.StartDate).ThenBy(f => f.Id).FirstOrDefault();
            if (next is null) break;
            applied.Add(next.Id);
            if (next.EndDate is null) return new OfflineDeadline(null, "FAILURE_ANNOUNCED_ONGOING", false);
            current = calendar.AddBusinessDays(next.EndDate.Value, 7);
            basis = "FAILURE_SHIFTED";
        }
        return new OfflineDeadline(current, basis, false);
    }
}
