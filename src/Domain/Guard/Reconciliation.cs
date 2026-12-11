using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;

namespace InvoiceOS.Domain.Guard;

public enum ReconSide { Ksef = 1, Erp = 2 }

public enum CoverageStatus { Unknown = 0, Complete = 1, Incomplete = 2, Stale = 3, NotInScope = 4 }

public enum MatchStatus { Unmatched = 0, MatchedByKsefNumber = 1, MatchedByComposite = 2, Ambiguous = 3, Duplicate = 4 }

public enum ComparisonStatus { NotCompared = 0, Agree = 1, AmountDiffers = 2, CurrencyDiffers = 3, NotComparable = 4 }

public enum PostingStatus { Unknown = 0, Buffer = 1, Posted = 2, NotApplicable = 3 }

public enum Severity { Info = 0, Low = 1, Medium = 2, High = 3 }

/// <summary>Finding codes. Ordering is part of the deterministic output ordering.</summary>
public enum FindingCode
{
    PossibleDuplicate = 1,
    Ambiguous = 2,
    CurrencyMismatch = 3,
    AmountMismatch = 4,
    MissingInErp = 5,
    NotFoundInKsef = 6,
    CoverageIncomplete = 7,
    NotPostedInErp = 8,
    CorrectionUnlinked = 9,
    OutOfScope = 10,
    MatchedComposite = 11,
    MatchedExact = 12,
}

public static class FindingCodes
{
    public static string ToCode(this FindingCode c) => c switch
    {
        FindingCode.PossibleDuplicate => "POSSIBLE_DUPLICATE",
        FindingCode.Ambiguous => "AMBIGUOUS",
        FindingCode.CurrencyMismatch => "CURRENCY_MISMATCH",
        FindingCode.AmountMismatch => "AMOUNT_MISMATCH",
        FindingCode.MissingInErp => "MISSING_IN_ERP",
        FindingCode.NotFoundInKsef => "NOT_FOUND_IN_KSEF",
        FindingCode.CoverageIncomplete => "COVERAGE_INCOMPLETE",
        FindingCode.NotPostedInErp => "NOT_POSTED_IN_ERP",
        FindingCode.CorrectionUnlinked => "CORRECTION_UNLINKED",
        FindingCode.OutOfScope => "OUT_OF_SCOPE",
        FindingCode.MatchedComposite => "MATCHED_COMPOSITE",
        FindingCode.MatchedExact => "MATCHED_EXACT",
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    public static bool RequiresReview(this FindingCode c) =>
        c is not (FindingCode.MatchedExact or FindingCode.MatchedComposite or FindingCode.OutOfScope);
}

public sealed record ReconRecord(string RecordId, ReconSide Side, NormalizedDocument Doc);

/// <summary>Memory-bounded input for reconciliation. The engine and the finding merge read only the header fields kept here; lines,
/// names, validation issues, source paths and raw text are dropped (statuses are kept, so Missing/Invalid stay distinguishable).
/// <c>ReconProjectionTests</c> prove the result (findings, evidence hashes, result hash) is identical with full documents.</summary>
public static class ReconProjection
{
    public static NormalizedDocument Slim(NormalizedDocument d) => new()
    {
        Source = d.Source,
        SchemaVersion = string.Intern(d.SchemaVersion),
        ParserVersion = string.Intern(d.ParserVersion),
        KsefNumber = Strip(d.KsefNumber),
        InvoiceNumber = Strip(d.InvoiceNumber),
        DocumentType = Strip(d.DocumentType, intern: true),
        IssuerNip = Strip(d.IssuerNip),
        IssueDate = Strip(d.IssueDate),
        Currency = Strip(d.Currency, intern: true),
        GrossTotal = Strip(d.GrossTotal),
        CorrectedKsefNumbers = d.CorrectedKsefNumbers.Count == 0 ? [] : d.CorrectedKsefNumbers.ToArray(),
        Direction = d.Direction,
        PostingState = d.PostingState,
        OutOfKsefScope = d.OutOfKsefScope,
    };

    private static FieldValue<T> Strip<T>(FieldValue<T> f) => new(f.Status, f.Value, null, null);

    private static FieldValue<string> Strip(FieldValue<string> f, bool intern) =>
        new(f.Status, intern && f.Value is not null ? string.Intern(f.Value) : f.Value, null, null);
}

/// <summary>Coverage of one source snapshot. Only COMPLETE coverage permits confident "missing" claims.</summary>
public sealed record SourceCoverage(CoverageStatus Status, DateOnly? PeriodFrom, DateOnly? PeriodTo, IReadOnlySet<DocumentDirection> Directions, string? Reason)
{
    public static readonly IReadOnlySet<DocumentDirection> AllDirections =
        new HashSet<DocumentDirection> { DocumentDirection.Incoming, DocumentDirection.Outgoing, DocumentDirection.ThirdParty, DocumentDirection.Unknown };

    public static SourceCoverage Simple(CoverageStatus status) => new(status, null, null, AllDirections, null);

    /// <summary>Coverage applicable to one document: NotInScope when the document falls outside the snapshot's declared
    /// direction/period (not a claim of illegality), else the snapshot status.</summary>
    public CoverageStatus For(NormalizedDocument doc)
    {
        if (doc.Direction != DocumentDirection.Unknown && !Directions.Contains(doc.Direction)) return CoverageStatus.NotInScope;
        if (doc.IssueDate.IsPresent)
        {
            var d = doc.IssueDate.Value;
            if (PeriodFrom is { } f && d < f) return CoverageStatus.NotInScope;
            if (PeriodTo is { } t && d > t) return CoverageStatus.NotInScope;
        }
        return Status;
    }
}

public sealed record ReconciliationPolicy(string RuleVersion = ReconciliationPolicy.CurrentVersion, decimal AmountTolerance = 0m, bool RequirePostedInErp = false)
{
    public const string CurrentVersion = "GUARD-RECON-1.0";
}

public sealed record ReconciliationInput(
    Guid TenantId,
    Guid CompanyId,
    IReadOnlyList<ReconRecord> Ksef,
    IReadOnlyList<ReconRecord> Erp,
    SourceCoverage KsefCoverage,
    SourceCoverage ErpCoverage,
    ReconciliationPolicy Policy);

public sealed record ReconFinding(
    string IssueKey,
    FindingCode Code,
    Severity Severity,
    MatchStatus Match,
    ComparisonStatus Comparison,
    PostingStatus Posting,
    CoverageStatus Coverage,
    IReadOnlyList<string> KsefRecordIds,
    IReadOnlyList<string> ErpRecordIds,
    IReadOnlyDictionary<string, string?> Evidence,
    string EvidenceHash,
    string ReasonCode)
{
    public string CodeText => Code.ToCode();
}

public sealed record ReconDenominator(int KsefDocuments, int ErpRecords, int Matched, int Excluded, int Unresolved, int CoverageLimited);

public sealed record ReconciliationResult(string RuleVersion, IReadOnlyList<ReconFinding> Findings, ReconDenominator Denominator, string ResultHash);

/// <summary>
/// Deterministic, coverage-aware KSeF ↔ ERP comparison. Pure function of its input: the same snapshot yields the same findings in
/// the same order with the same hashes. It records evidence only; it never mutates sources and never asserts tax compliance.
/// </summary>
public static class ReconciliationEngine
{
    public static ReconciliationResult Run(ReconciliationInput input)
    {
        var findings = new List<ReconFinding>();

        // 1. Index KSeF documents by exact scoped KSeF number and by composite fallback identity.
        var ksefByNumber = new SortedDictionary<string, List<ReconRecord>>(StringComparer.Ordinal);
        var ksefWithoutNumber = new List<ReconRecord>();
        foreach (var r in input.Ksef.OrderBy(r => r.RecordId, StringComparer.Ordinal))
        {
            var k = NormalizeKsef(r.Doc.KsefNumber);
            if (k is null) { ksefWithoutNumber.Add(r); continue; }
            Add(ksefByNumber, k, r);
        }
        var ksefByComposite = new Dictionary<string, List<ReconRecord>>(StringComparer.Ordinal);
        foreach (var list in ksefByNumber.Values)
            foreach (var r in list)
            {
                var c = CompositeKey(r.Doc);
                if (c is not null) Add(ksefByComposite, c, r);
            }

        // 2. Assign ERP records to KSeF identities: exact KSeF number first, composite fallback second.
        var erpByNumber = new SortedDictionary<string, List<ReconRecord>>(StringComparer.Ordinal);
        var erpUnlinked = new List<ReconRecord>();
        var erpAmbiguous = new List<(ReconRecord Erp, List<ReconRecord> Candidates)>();
        var compositeLinked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in input.Erp.OrderBy(r => r.RecordId, StringComparer.Ordinal))
        {
            var k = NormalizeKsef(e.Doc.KsefNumber);
            if (k is not null) { Add(erpByNumber, k, e); continue; }
            var c = CompositeKey(e.Doc);
            if (c is not null && ksefByComposite.TryGetValue(c, out var candidates))
            {
                var distinct = candidates.Select(x => NormalizeKsef(x.Doc.KsefNumber)!).Distinct(StringComparer.Ordinal).ToList();
                if (distinct.Count == 1)
                {
                    Add(erpByNumber, distinct[0], e);
                    compositeLinked.Add(e.RecordId);
                    continue;
                }
                erpAmbiguous.Add((e, candidates));
                continue;
            }
            erpUnlinked.Add(e);
        }

        // 3. Evaluate each identity group.
        var allKeys = new SortedSet<string>(ksefByNumber.Keys, StringComparer.Ordinal);
        allKeys.UnionWith(erpByNumber.Keys);
        foreach (var key in allKeys)
        {
            var ks = ksefByNumber.TryGetValue(key, out var kl) ? kl : [];
            var es = erpByNumber.TryGetValue(key, out var el) ? el : [];
            findings.Add(EvaluateGroup(input, "K:" + key, ks, es, es.Any(e => compositeLinked.Contains(e.RecordId))));
        }

        // 4. ERP records with no KSeF number and no composite candidate.
        var erpUnlinkedByComposite = erpUnlinked.GroupBy(e => CompositeKey(e.Doc) ?? "E:" + e.RecordId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal);
        foreach (var g in erpUnlinkedByComposite)
        {
            var es = g.ToList();
            findings.Add(EvaluateGroup(input, g.Key.StartsWith("E:", StringComparison.Ordinal) ? g.Key : "F:" + g.Key, [], es, false));
        }

        foreach (var (erp, candidates) in erpAmbiguous)
        {
            var ev = BaseEvidence([], [erp]);
            ev["candidateCount"] = candidates.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            findings.Add(Make(input, "E:" + erp.RecordId, FindingCode.Ambiguous, MatchStatus.Ambiguous, ComparisonStatus.NotCompared,
                Posting(erp), input.KsefCoverage.For(erp.Doc), candidates.Select(c => c.RecordId), [erp.RecordId], ev, "MULTIPLE_COMPOSITE_CANDIDATES"));
        }

        // 5. KSeF records without KSeF number (manual XML uploads) cannot be identity-matched exactly.
        foreach (var r in ksefWithoutNumber)
        {
            var ev = BaseEvidence([r], []);
            findings.Add(Make(input, "M:" + r.RecordId, FindingCode.Ambiguous, MatchStatus.Unmatched, ComparisonStatus.NotCompared,
                PostingStatus.NotApplicable, input.KsefCoverage.For(r.Doc), [r.RecordId], [], ev, "KSEF_NUMBER_MISSING"));
        }

        // 6. Correction relations: a correction referencing an original absent from the KSeF snapshot is reported, coverage-aware.
        var knownNumbers = new HashSet<string>(ksefByNumber.Keys, StringComparer.Ordinal);
        foreach (var r in input.Ksef.OrderBy(r => r.RecordId, StringComparer.Ordinal))
        {
            foreach (var orig in r.Doc.CorrectedKsefNumbers.Select(n => n.Trim().ToUpperInvariant()).Distinct().OrderBy(x => x, StringComparer.Ordinal))
            {
                if (knownNumbers.Contains(orig)) continue;
                var ev = BaseEvidence([r], []);
                ev["correctedKsefNumber"] = orig;
                var cov = input.KsefCoverage.Status;
                findings.Add(Make(input, "C:" + NormalizeKsef(r.Doc.KsefNumber) + ">" + orig, FindingCode.CorrectionUnlinked, MatchStatus.Unmatched,
                    ComparisonStatus.NotCompared, PostingStatus.NotApplicable, cov, [r.RecordId], [], ev,
                    "ORIGINAL_NOT_IN_SNAPSHOT"));
            }
        }

        var ordered = findings.OrderBy(f => (int)f.Code).ThenBy(f => f.IssueKey, StringComparer.Ordinal).ToList();
        var denominator = new ReconDenominator(
            input.Ksef.Count,
            input.Erp.Count,
            ordered.Count(f => f.Code is FindingCode.MatchedExact or FindingCode.MatchedComposite),
            ordered.Count(f => f.Code == FindingCode.OutOfScope),
            ordered.Count(f => f.Code.RequiresReview() && f.Code != FindingCode.CoverageIncomplete),
            ordered.Count(f => f.Code == FindingCode.CoverageIncomplete));
        var resultHash = Hashing.StableKey([input.Policy.RuleVersion, .. ordered.Select(f => f.IssueKey + "=" + f.EvidenceHash)]);
        return new ReconciliationResult(input.Policy.RuleVersion, ordered, denominator, resultHash);
    }

    private static ReconFinding EvaluateGroup(ReconciliationInput input, string identity, List<ReconRecord> ks, List<ReconRecord> es, bool composite)
    {
        var ev = BaseEvidence(ks, es);
        var kIds = ks.Select(k => k.RecordId);
        var eIds = es.Select(e => e.RecordId);

        // Duplicates take precedence over any match.
        if (ks.Count > 1 || es.Count > 1)
        {
            var reason = ks.Count > 1 && es.Count > 1 ? "DUPLICATE_BOTH_SIDES" : ks.Count > 1 ? "DUPLICATE_KSEF_OBSERVATIONS" : "DUPLICATE_ERP_RECORDS";
            return Make(input, identity, FindingCode.PossibleDuplicate, MatchStatus.Duplicate, ComparisonStatus.NotCompared,
                es.Count == 1 ? Posting(es[0]) : PostingStatus.Unknown, CoverageStatus.Unknown, kIds, eIds, ev, reason);
        }

        if (ks.Count == 1 && es.Count == 0)
        {
            var k = ks[0];
            var cov = input.ErpCoverage.For(k.Doc);
            return cov switch
            {
                CoverageStatus.Complete => Make(input, identity, FindingCode.MissingInErp, MatchStatus.Unmatched, ComparisonStatus.NotCompared, PostingStatus.Unknown, cov, kIds, eIds, ev, "NOT_IN_COMPLETE_ERP_SNAPSHOT"),
                CoverageStatus.NotInScope => Make(input, identity, FindingCode.OutOfScope, MatchStatus.Unmatched, ComparisonStatus.NotCompared, PostingStatus.NotApplicable, cov, kIds, eIds, ev, "OUTSIDE_ERP_SNAPSHOT_SCOPE"),
                _ => Make(input, identity, FindingCode.CoverageIncomplete, MatchStatus.Unmatched, ComparisonStatus.NotCompared, PostingStatus.Unknown, cov, kIds, eIds, ev, "ERP_COVERAGE_" + cov.ToString().ToUpperInvariant()),
            };
        }

        if (ks.Count == 0 && es.Count == 1)
        {
            var e = es[0];
            if (e.Doc.OutOfKsefScope)
                return Make(input, identity, FindingCode.OutOfScope, MatchStatus.Unmatched, ComparisonStatus.NotCompared, Posting(e), CoverageStatus.NotInScope, kIds, eIds, ev, "DECLARED_OUTSIDE_KSEF");
            var cov = input.KsefCoverage.For(e.Doc);
            return cov switch
            {
                CoverageStatus.Complete => Make(input, identity, FindingCode.NotFoundInKsef, MatchStatus.Unmatched, ComparisonStatus.NotCompared, Posting(e), cov, kIds, eIds, ev, "NOT_IN_COVERED_KSEF_SNAPSHOT"),
                CoverageStatus.NotInScope => Make(input, identity, FindingCode.OutOfScope, MatchStatus.Unmatched, ComparisonStatus.NotCompared, Posting(e), cov, kIds, eIds, ev, "OUTSIDE_KSEF_SNAPSHOT_SCOPE"),
                _ => Make(input, identity, FindingCode.CoverageIncomplete, MatchStatus.Unmatched, ComparisonStatus.NotCompared, Posting(e), cov, kIds, eIds, ev, "KSEF_COVERAGE_" + cov.ToString().ToUpperInvariant()),
            };
        }

        // Exactly one on each side: compare.
        var kd = ks[0].Doc;
        var ed = es[0].Doc;
        var match = composite ? MatchStatus.MatchedByComposite : MatchStatus.MatchedByKsefNumber;
        var posting = Posting(es[0]);
        var coverage = Combine(input.KsefCoverage.For(kd), input.ErpCoverage.For(ed));
        if (!kd.Currency.IsPresent || !ed.Currency.IsPresent)
            return Make(input, identity, FindingCode.Ambiguous, match, ComparisonStatus.NotComparable, posting, coverage, kIds, eIds, ev, "CURRENCY_MISSING");
        if (!string.Equals(kd.Currency.Value, ed.Currency.Value, StringComparison.Ordinal))
            return Make(input, identity, FindingCode.CurrencyMismatch, match, ComparisonStatus.CurrencyDiffers, posting, coverage, kIds, eIds, ev, "DIFFERENT_CURRENCY_NO_CONVERSION");
        if (!kd.GrossTotal.IsPresent || !ed.GrossTotal.IsPresent)
            return Make(input, identity, FindingCode.Ambiguous, match, ComparisonStatus.NotComparable, posting, coverage, kIds, eIds, ev, "GROSS_MISSING");
        var diff = kd.GrossTotal.Value - ed.GrossTotal.Value;
        ev["grossDifference"] = DecimalText.Format2(diff);
        if (Math.Abs(diff) > input.Policy.AmountTolerance)
            return Make(input, identity, FindingCode.AmountMismatch, match, ComparisonStatus.AmountDiffers, posting, coverage, kIds, eIds, ev, "GROSS_DIFFERS");
        if (input.Policy.RequirePostedInErp && posting != PostingStatus.Posted)
            return Make(input, identity, FindingCode.NotPostedInErp, match, ComparisonStatus.Agree, posting, coverage, kIds, eIds, ev, "ERP_RECORD_NOT_POSTED");
        return Make(input, identity, composite ? FindingCode.MatchedComposite : FindingCode.MatchedExact, match, ComparisonStatus.Agree, posting, coverage, kIds, eIds, ev,
            composite ? "COMPOSITE_IDENTITY_AGREES" : "REFERENCE_CURRENCY_GROSS_AGREE");
    }

    private static CoverageStatus Combine(CoverageStatus a, CoverageStatus b) =>
        a == CoverageStatus.Complete && b == CoverageStatus.Complete ? CoverageStatus.Complete : (a == CoverageStatus.Complete ? b : a);

    private static PostingStatus Posting(ReconRecord e) => e.Doc.PostingState switch
    {
        ErpPostingState.Posted => PostingStatus.Posted,
        ErpPostingState.Buffer => PostingStatus.Buffer,
        _ => PostingStatus.Unknown,
    };

    private static ReconFinding Make(ReconciliationInput input, string identity, FindingCode code, MatchStatus match, ComparisonStatus cmp, PostingStatus posting,
        CoverageStatus coverage, IEnumerable<string> kIds, IEnumerable<string> eIds, Dictionary<string, string?> evidence, string reason)
    {
        var k = kIds.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var e = eIds.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var issueKey = Hashing.StableKey(input.TenantId.ToString("N"), input.CompanyId.ToString("N"), identity);
        var evHash = Hashing.StableKey(
            [code.ToCode(), reason, match.ToString(), cmp.ToString(), posting.ToString(), coverage.ToString(), string.Join(',', k), string.Join(',', e),
            .. evidence.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value)]);
        return new ReconFinding(issueKey, code, SeverityOf(code), match, cmp, posting, coverage, k, e, evidence, evHash, reason);
    }

    private static Severity SeverityOf(FindingCode c) => c switch
    {
        FindingCode.PossibleDuplicate or FindingCode.AmountMismatch or FindingCode.CurrencyMismatch or FindingCode.MissingInErp or FindingCode.NotFoundInKsef => Severity.High,
        FindingCode.Ambiguous or FindingCode.CoverageIncomplete or FindingCode.NotPostedInErp => Severity.Medium,
        FindingCode.CorrectionUnlinked => Severity.Low,
        _ => Severity.Info,
    };

    private static Dictionary<string, string?> BaseEvidence(IReadOnlyList<ReconRecord> ks, IReadOnlyList<ReconRecord> es)
    {
        var ev = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (ks.Count == 1) AddDocEvidence(ev, "ksef.", ks[0].Doc);
        if (es.Count == 1) AddDocEvidence(ev, "erp.", es[0].Doc);
        if (ks.Count > 1) ev["ksef.count"] = ks.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (es.Count > 1) ev["erp.count"] = es.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ev;
    }

    private static void AddDocEvidence(Dictionary<string, string?> ev, string prefix, NormalizedDocument d)
    {
        ev[prefix + "ksefNumber"] = d.KsefNumber.IsPresent ? d.KsefNumber.Value : null;
        ev[prefix + "invoiceNumber"] = d.InvoiceNumber.IsPresent ? d.InvoiceNumber.Value : null;
        ev[prefix + "currency"] = d.Currency.IsPresent ? d.Currency.Value : null;
        ev[prefix + "gross"] = d.GrossTotal.IsPresent ? DecimalText.Format2(d.GrossTotal.Value) : null;
        ev[prefix + "grossStatus"] = d.GrossTotal.Status.ToString();
        ev[prefix + "issueDate"] = d.IssueDate.IsPresent ? d.IssueDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;
        ev[prefix + "documentType"] = d.DocumentType.IsPresent ? d.DocumentType.Value : null;
    }

    public static string? NormalizeKsef(FieldValue<string> v) => v.IsPresent && !string.IsNullOrWhiteSpace(v.Value) ? v.Value!.Trim().ToUpperInvariant() : null;

    /// <summary>Composite fallback identity: issuer NIP + normalized invoice number (+ document type when present). Explicit
    /// normalization: trim, upper-case, collapse internal whitespace. Never amount-only, never fuzzy.</summary>
    public static string? CompositeKey(NormalizedDocument d)
    {
        var nip = d.IssuerNip.IsPresent ? Nip.Normalize(d.IssuerNip.Value) : null;
        if (nip is null || !d.InvoiceNumber.IsPresent) return null;
        var number = string.Join(' ', d.InvoiceNumber.Value!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        return nip + "|" + number;
    }

    private static void Add<TKey>(IDictionary<TKey, List<ReconRecord>> d, TKey key, ReconRecord r)
    {
        if (!d.TryGetValue(key, out var l)) d[key] = l = [];
        l.Add(r);
    }
}
