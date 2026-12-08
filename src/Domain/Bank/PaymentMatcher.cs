using System.Text.RegularExpressions;
using InvoiceOS.Domain.Common;

namespace InvoiceOS.Domain.Bank;

public enum OpenItemKind
{
    Receivable = 1, // our outgoing invoice: payment expected as bank credit
    Payable = 2,    // incoming invoice: payment expected as bank debit
}

public sealed record OpenItem(string ItemId, OpenItemKind Kind, string InvoiceNumber, string? KsefNumber, decimal Gross, CurrencyCode Currency, decimal AlreadyAllocated);

public enum PaymentLinkBasis
{
    ReferenceFull = 1,
    ReferencePartial = 2,
    ReferenceMulti = 3,
    ReferenceOverpayment = 4,
    Refund = 5,
    AmountOnlySuggestion = 6,
}

public enum PaymentMatchOutcome
{
    Proposed = 1,      // deterministic reference-based proposal; still requires human confirmation before any external effect
    NeedsReview = 2,   // overpayment, amount-only suggestion, ambiguous or currency issues
    Unmatched = 3,
}

public sealed record PaymentLink(string ItemId, decimal AllocatedAmount, PaymentLinkBasis Basis);

public sealed record PaymentMatch(string TransactionRef, PaymentMatchOutcome Outcome, string ReasonCode, IReadOnlyList<PaymentLink> Links);

/// <summary>
/// Deterministic bank ↔ invoice matching. Reference evidence (invoice/KSeF number found in remittance text) is required for a
/// proposal; an amount-only coincidence is only a suggestion for review. Currencies are never converted. Allocations across
/// several transactions accumulate (partial and multiple payments). This component never initiates, approves or alters payments.
/// </summary>
public static class PaymentMatcher
{
    public const string Version = "BANK-MATCH-1.0";

    public static IReadOnlyList<PaymentMatch> Match(IEnumerable<BankTransaction> transactions, IReadOnlyList<OpenItem> items)
    {
        var outstanding = items.ToDictionary(i => i.ItemId, i => i.Gross - i.AlreadyAllocated, StringComparer.Ordinal);
        var results = new List<PaymentMatch>();
        foreach (var tx in transactions.OrderBy(t => t.BookingDate).ThenBy(t => t.ExternalRef, StringComparer.Ordinal))
        {
            results.Add(MatchOne(tx, items, outstanding));
        }
        return results;
    }

    private static PaymentMatch MatchOne(BankTransaction tx, IReadOnlyList<OpenItem> items, Dictionary<string, decimal> outstanding)
    {
        if (tx.Reversal) return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "REVERSAL_ENTRY", []);
        var text = NormalizeText(tx.RemittanceText);
        var referenced = items.Where(i => ReferencedIn(text, i)).OrderBy(i => i.ItemId, StringComparer.Ordinal).ToList();
        var isCredit = tx.Amount > 0;
        var abs = Math.Abs(tx.Amount);

        if (referenced.Count > 0)
        {
            var wrongCurrency = referenced.Where(i => i.Currency != tx.Currency).ToList();
            if (wrongCurrency.Count > 0)
                return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "CURRENCY_MISMATCH", []);

            // Refunds: credit referencing a payable, or debit referencing a receivable.
            var refunds = referenced.Where(i => (i.Kind == OpenItemKind.Payable && isCredit) || (i.Kind == OpenItemKind.Receivable && !isCredit)).ToList();
            if (refunds.Count == referenced.Count)
            {
                if (refunds.Count == 1)
                    return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "REFUND_REFERENCED", [new PaymentLink(refunds[0].ItemId, -abs, PaymentLinkBasis.Refund)]);
                return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "REFUND_AMBIGUOUS", []);
            }
            var directional = referenced.Where(i => (i.Kind == OpenItemKind.Receivable && isCredit) || (i.Kind == OpenItemKind.Payable && !isCredit)).ToList();
            if (directional.Count != referenced.Count)
                return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "MIXED_DIRECTION_REFERENCES", []);

            if (directional.Count == 1)
            {
                var item = directional[0];
                var o = outstanding[item.ItemId];
                if (o <= 0) return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "ITEM_ALREADY_SETTLED", [new PaymentLink(item.ItemId, abs, PaymentLinkBasis.ReferenceOverpayment)]);
                if (abs == o)
                {
                    outstanding[item.ItemId] = 0;
                    return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.Proposed, "REFERENCE_FULL", [new PaymentLink(item.ItemId, abs, PaymentLinkBasis.ReferenceFull)]);
                }
                if (abs < o)
                {
                    outstanding[item.ItemId] = o - abs;
                    return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.Proposed, "REFERENCE_PARTIAL", [new PaymentLink(item.ItemId, abs, PaymentLinkBasis.ReferencePartial)]);
                }
                return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "REFERENCE_OVERPAYMENT", [new PaymentLink(item.ItemId, abs, PaymentLinkBasis.ReferenceOverpayment)]);
            }

            var sum = directional.Sum(i => Math.Max(0, outstanding[i.ItemId]));
            if (sum == abs && directional.All(i => outstanding[i.ItemId] > 0))
            {
                var links = directional.Select(i => new PaymentLink(i.ItemId, outstanding[i.ItemId], PaymentLinkBasis.ReferenceMulti)).ToList();
                foreach (var i in directional) outstanding[i.ItemId] = 0;
                return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.Proposed, "REFERENCE_MULTI_EXACT", links);
            }
            return new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "REFERENCE_MULTI_AMOUNT_DIFFERS", []);
        }

        // No reference: amount-only candidates are suggestions requiring review, never confirmations.
        var candidates = items.Where(i => i.Currency == tx.Currency && outstanding[i.ItemId] == abs &&
                                          ((i.Kind == OpenItemKind.Receivable && isCredit) || (i.Kind == OpenItemKind.Payable && !isCredit)))
            .OrderBy(i => i.ItemId, StringComparer.Ordinal).ToList();
        return candidates.Count switch
        {
            0 => new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.Unmatched, "NO_CANDIDATE", []),
            1 => new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "AMOUNT_ONLY_SINGLE_CANDIDATE", [new PaymentLink(candidates[0].ItemId, abs, PaymentLinkBasis.AmountOnlySuggestion)]),
            _ => new PaymentMatch(tx.ExternalRef, PaymentMatchOutcome.NeedsReview, "AMBIGUOUS_AMOUNT_CANDIDATES", []),
        };
    }

    private static readonly Regex Spaces = new(@"\s*([/\-])\s*", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static string NormalizeText(string? s) => " " + Spaces.Replace((s ?? "").ToUpperInvariant(), "$1") + " ";

    private static bool ReferencedIn(string normalizedText, OpenItem i)
    {
        if (!string.IsNullOrWhiteSpace(i.KsefNumber) && normalizedText.Contains(i.KsefNumber.ToUpperInvariant(), StringComparison.Ordinal)) return true;
        if (string.IsNullOrWhiteSpace(i.InvoiceNumber) || i.InvoiceNumber.Trim().Length < 3) return false;
        var token = NormalizeText(i.InvoiceNumber).Trim();
        var idx = normalizedText.IndexOf(token, StringComparison.Ordinal);
        while (idx >= 0)
        {
            // Token boundary: avoid matching FV/1 inside FV/10.
            var before = normalizedText[idx - 1];
            var afterPos = idx + token.Length;
            var after = afterPos < normalizedText.Length ? normalizedText[afterPos] : ' ';
            if (!char.IsLetterOrDigit(before) && !char.IsLetterOrDigit(after)) return true;
            idx = normalizedText.IndexOf(token, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }
}
