using System.Globalization;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Bank;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Imports;
using InvoiceOS.Domain.Security;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Connect;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;

namespace InvoiceOS.Infrastructure.Features.Bank;

public sealed record BankTransactionDto(Guid Id, Guid StatementId, DateOnly BookingDate, decimal Amount, string Currency, string? CounterpartyName,
    string? CounterpartyAccountMasked, string? RemittanceText, bool IsReversal, string MatchStatus, string? MatchReason);

public sealed record PaymentLinkDto(Guid Id, Guid TransactionId, Guid DocumentId, string? InvoiceNumber, string? KsefNumber, decimal? DocumentGross, string? DocumentCurrency,
    decimal AllocatedAmount, string Basis, string Status, Guid? DecidedBy, DateTimeOffset? DecidedAt);

public sealed record BankTransactionDetail(BankTransactionDto Transaction, IReadOnlyList<PaymentLinkDto> Links);

public sealed record ManualLinkRequest(Guid DocumentId, decimal Amount);

public sealed record BankStatementDto(Guid Id, Guid SnapshotId, string Format, string? AccountIbanMasked, int TransactionCount, DateTimeOffset CreatedAt);

public sealed record BankMatchSummary(int Considered, int Proposed, int NeedsReview, int NoCandidate);

/// <summary>Bank statement import (camt.053 / neutral CSV) and deterministic payment matching. InvoiceOS never initiates payments: links are
/// evidence that a booked bank entry settles a document, proposed by rules and confirmed by a person.</summary>
public sealed class BankService
{
    public static string MaskAccount(string? account)
    {
        if (string.IsNullOrWhiteSpace(account)) return "";
        var a = new string(account.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return a.Length <= 8 ? new string('•', a.Length) : a[..2] + new string('•', Math.Max(0, a.Length - 6)) + a[^4..];
    }

    public async Task<Page<BankTransactionDto>> ListAsync(DbSession s, Guid companyId, string? status, DateOnly? from, DateOnly? to, string? cursor, int? size)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var n = Paging.Size(size);
        var cur = Paging.Decode(cursor);
        DateOnly? curDate = cur is { Length: 2 } ? DateOnly.Parse(cur[0], CultureInfo.InvariantCulture) : null;
        Guid? curId = cur is { Length: 2 } ? Guid.Parse(cur[1]) : null;
        var rows = (await s.QueryAsync<BankTransactionDto>("""
            SELECT id, statement_id, booking_date, amount, currency, counterparty_name, counterparty_account_masked, remittance_text, is_reversal, match_status, match_reason
            FROM app.bank_transactions
            WHERE tenant_id = app.tenant_id() AND company_id = @companyId
              AND (@status::text IS NULL OR match_status = @status)
              AND (@from::date IS NULL OR booking_date >= @from) AND (@to::date IS NULL OR booking_date <= @to)
              AND (@curId::uuid IS NULL OR (booking_date, id) < (@curDate, @curId))
            ORDER BY booking_date DESC, id DESC LIMIT @limit
            """, new { companyId, status, from, to, curDate, curId, limit = n + 1 })).ToList();
        string? next = null;
        if (rows.Count > n)
        {
            rows = rows.Take(n).ToList();
            next = Paging.Encode(rows[^1].BookingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows[^1].Id.ToString());
        }
        return new Page<BankTransactionDto>(rows, next);
    }

    public async Task<IReadOnlyList<BankStatementDto>> StatementsAsync(DbSession s, Guid companyId)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        return (await s.QueryAsync<BankStatementDto>(
            "SELECT id, snapshot_id, format, account_iban_masked, transaction_count, created_at FROM app.bank_statements WHERE company_id = @companyId ORDER BY created_at DESC LIMIT 200",
            new { companyId })).ToList();
    }

    public async Task<BankTransactionDetail> GetAsync(DbSession s, Guid companyId, Guid id)
    {
        s.Context.Require(companyId, Permission.DocumentsRead);
        var tx = await s.QuerySingleOrDefaultAsync<BankTransactionDto>("""
            SELECT id, statement_id, booking_date, amount, currency, counterparty_name, counterparty_account_masked, remittance_text, is_reversal, match_status, match_reason
            FROM app.bank_transactions WHERE company_id = @companyId AND id = @id
            """, new { companyId, id }) ?? throw AppException.NotFound("Transakcja");
        return new BankTransactionDetail(tx, await LinksAsync(s, companyId, id));
    }

    private static async Task<IReadOnlyList<PaymentLinkDto>> LinksAsync(DbSession s, Guid companyId, Guid txId) =>
        (await s.QueryAsync<PaymentLinkDto>("""
            SELECT l.id, l.transaction_id, l.document_id, d.invoice_number, d.ksef_number, d.gross_total AS document_gross, d.currency AS document_currency,
                   l.allocated_amount, l.basis, l.status, l.decided_by, l.decided_at
            FROM app.payment_links l JOIN app.documents d ON d.tenant_id = l.tenant_id AND d.company_id = l.company_id AND d.id = l.document_id
            WHERE l.company_id = @companyId AND l.transaction_id = @txId ORDER BY l.created_at
            """, new { companyId, txId })).ToList();

    public async Task ConfirmAsync(DbSession s, Guid companyId, Guid txId)
    {
        s.Context.RequireWritable(companyId, Permission.FindingsReview);
        var n = await s.ExecuteAsync("""
            UPDATE app.payment_links SET status = 'CONFIRMED', decided_by = app.user_id(), decided_at = now()
            WHERE company_id = @companyId AND transaction_id = @txId AND status = 'PROPOSED'
            """, new { companyId, txId });
        if (n == 0) throw AppException.Conflict("NOTHING_TO_CONFIRM", "Brak propozycji do potwierdzenia.");
        await s.ExecuteAsync("UPDATE app.bank_transactions SET match_status = 'CONFIRMED' WHERE company_id = @companyId AND id = @txId", new { companyId, txId });
        await s.AuditAsync("bank.match_confirmed", "bank_transaction", txId.ToString(), companyId, new { links = n });
    }

    public async Task RejectAsync(DbSession s, Guid companyId, Guid txId)
    {
        s.Context.RequireWritable(companyId, Permission.FindingsReview);
        var n = await s.ExecuteAsync("""
            UPDATE app.payment_links SET status = 'REJECTED', decided_by = app.user_id(), decided_at = now()
            WHERE company_id = @companyId AND transaction_id = @txId AND status = 'PROPOSED'
            """, new { companyId, txId });
        var confirmed = await s.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM app.payment_links WHERE company_id = @companyId AND transaction_id = @txId AND status = 'CONFIRMED')", new { companyId, txId });
        await s.ExecuteAsync("UPDATE app.bank_transactions SET match_status = @st WHERE company_id = @companyId AND id = @txId",
            new { companyId, txId, st = confirmed ? "CONFIRMED" : "REJECTED" });
        await s.AuditAsync("bank.match_rejected", "bank_transaction", txId.ToString(), companyId, new { links = n });
    }

    /// <summary>Manual allocation by a reviewer. Same currency only (no conversion), allocation bounded by the open amount of both sides.</summary>
    public async Task<Guid> ManualLinkAsync(DbSession s, Guid companyId, Guid txId, ManualLinkRequest r)
    {
        s.Context.RequireWritable(companyId, Permission.FindingsReview);
        if (r.Amount <= 0 || decimal.Round(r.Amount, 2) != r.Amount) throw AppException.Invalid("AMOUNT_INVALID", "Kwota musi być dodatnia, z dokładnością do grosza.");
        var tx = await s.QuerySingleOrDefaultAsync<(decimal Amount, string Currency)?>(
            "SELECT amount, currency FROM app.bank_transactions WHERE company_id = @companyId AND id = @txId FOR UPDATE", new { companyId, txId })
            ?? throw AppException.NotFound("Transakcja");
        var doc = await s.QuerySingleOrDefaultAsync<(decimal? Gross, string? Currency)?>(
            "SELECT gross_total, currency FROM app.documents WHERE company_id = @companyId AND id = @docId", new { companyId, docId = r.DocumentId })
            ?? throw AppException.NotFound("Dokument");
        if (doc.Gross is null || doc.Currency is null) throw AppException.Invalid("DOCUMENT_AMOUNT_UNKNOWN", "Dokument nie ma znanej kwoty brutto lub waluty.");
        if (doc.Currency != tx.Currency) throw AppException.Invalid("CURRENCY_MISMATCH", "Waluta transakcji i dokumentu różni się; przeliczenia nie są wykonywane.");
        var txUsed = await s.ExecuteScalarAsync<decimal>(
            "SELECT coalesce(sum(allocated_amount), 0) FROM app.payment_links WHERE company_id = @companyId AND transaction_id = @txId AND status <> 'REJECTED'", new { companyId, txId });
        var docUsed = await s.ExecuteScalarAsync<decimal>(
            "SELECT coalesce(sum(allocated_amount), 0) FROM app.payment_links WHERE company_id = @companyId AND document_id = @docId AND status <> 'REJECTED'", new { companyId, docId = r.DocumentId });
        if (txUsed + r.Amount > Math.Abs(tx.Amount)) throw AppException.Invalid("EXCEEDS_TRANSACTION", "Kwota przekracza nierozliczoną część transakcji.");
        if (docUsed + r.Amount > Math.Abs(doc.Gross.Value)) throw AppException.Invalid("EXCEEDS_DOCUMENT", "Kwota przekracza nierozliczoną część dokumentu.");
        var id = Guid.CreateVersion7();
        var inserted = await s.ExecuteAsync("""
            INSERT INTO app.payment_links (tenant_id, company_id, id, transaction_id, document_id, allocated_amount, basis, status, decided_by, decided_at)
            VALUES (app.tenant_id(), @companyId, @id, @txId, @docId, @amount, 'MANUAL', 'CONFIRMED', app.user_id(), now())
            ON CONFLICT (tenant_id, company_id, transaction_id, document_id) DO NOTHING
            """, new { companyId, id, txId, docId = r.DocumentId, amount = r.Amount });
        if (inserted == 0) throw AppException.Conflict("LINK_EXISTS", "To powiązanie już istnieje — potwierdź lub odrzuć istniejącą propozycję.");
        await s.ExecuteAsync("UPDATE app.bank_transactions SET match_status = 'CONFIRMED', match_reason = 'MANUAL' WHERE company_id = @companyId AND id = @txId", new { companyId, txId });
        await s.AuditAsync("bank.manual_link", "bank_transaction", txId.ToString(), companyId, new { document = r.DocumentId });
        return id;
    }

    /// <summary>Runs the deterministic matcher over transactions not yet decided. Bounded per call.</summary>
    public static async Task<BankMatchSummary> MatchAsync(DbSession s, Guid companyId, int maxTransactions = 5000)
    {
        var txRows = (await s.QueryAsync<(Guid Id, string Ref, DateOnly Date, decimal Amount, string Currency, string? Name, string? Text, bool Reversal, string[] EndToEnd)>("""
            SELECT id, bank_ref, booking_date, amount, currency, counterparty_name, remittance_text, is_reversal, end_to_end_ids FROM app.bank_transactions
            WHERE company_id = @companyId AND match_status IN ('UNMATCHED','NO_CANDIDATE') ORDER BY booking_date, id LIMIT @maxTransactions
            """, new { companyId, maxTransactions })).ToList();
        if (txRows.Count == 0) return new BankMatchSummary(0, 0, 0, 0);
        var minDate = txRows.Min(t => t.Date).AddMonths(-18);
        var items = (await s.QueryAsync<(Guid Id, string Direction, string? Number, string? Ksef, decimal Gross, string Currency, decimal Allocated)>("""
            SELECT d.id, d.direction, d.invoice_number, d.ksef_number, d.gross_total, d.currency,
                   coalesce((SELECT sum(l.allocated_amount) FROM app.payment_links l WHERE l.tenant_id = d.tenant_id AND l.company_id = d.company_id
                              AND l.document_id = d.id AND l.status <> 'REJECTED'), 0)
            FROM app.documents d
            WHERE d.company_id = @companyId AND d.source IN ('KSEF','MANUAL_XML') AND d.direction IN ('OUTGOING','INCOMING')
              AND d.gross_total IS NOT NULL AND d.currency IS NOT NULL AND d.invoice_number IS NOT NULL AND (d.issue_date IS NULL OR d.issue_date >= @minDate)
            """, new { companyId, minDate })).ToList();
        var open = items.Where(i => i.Gross - i.Allocated != 0)
            .Select(i => new OpenItem(i.Id.ToString(), i.Direction == "OUTGOING" ? OpenItemKind.Receivable : OpenItemKind.Payable, i.Number!, i.Ksef, i.Gross,
                CurrencyCode.Parse(i.Currency), i.Allocated)).ToList();
        var byRef = txRows.ToDictionary(t => t.Id.ToString(), t => t);
        // The matcher reads references from the transaction text: end-to-end ids (set by the payer, often the invoice number) are
        // appended to the remittance text so that a payment identified only by its end-to-end id can still be matched.
        var matches = PaymentMatcher.Match(txRows.Select(t => new BankTransaction(t.Id.ToString(), t.Date, t.Amount, CurrencyCode.Parse(t.Currency), t.Name, null,
            MatchText(t.Text, t.EndToEnd), t.EndToEnd, t.Reversal)), open);
        int proposed = 0, review = 0, none = 0;
        var linkTx = new List<Guid>(); var linkDoc = new List<Guid>(); var linkAmt = new List<decimal>(); var linkBasis = new List<string>();
        var stTx = new List<Guid>(); var stStatus = new List<string>(); var stReason = new List<string>();
        foreach (var m in matches)
        {
            var txId = byRef[m.TransactionRef].Id;
            var status = m.Outcome switch
            {
                PaymentMatchOutcome.Proposed => "PROPOSED",
                PaymentMatchOutcome.NeedsReview => "NEEDS_REVIEW",
                _ => "NO_CANDIDATE",
            };
            if (status == "PROPOSED") proposed++; else if (status == "NEEDS_REVIEW") review++; else none++;
            stTx.Add(txId); stStatus.Add(status); stReason.Add(m.ReasonCode);
            foreach (var l in m.Links)
            {
                linkTx.Add(txId); linkDoc.Add(Guid.Parse(l.ItemId)); linkAmt.Add(l.AllocatedAmount); linkBasis.Add(l.Basis.ToString());
            }
        }
        if (linkTx.Count > 0)
            await s.ExecuteAsync("""
                INSERT INTO app.payment_links (tenant_id, company_id, transaction_id, document_id, allocated_amount, basis)
                SELECT app.tenant_id(), @companyId, u.tx, u.doc, u.amt, u.basis FROM unnest(@tx, @doc, @amt, @basis) AS u(tx, doc, amt, basis)
                ON CONFLICT (tenant_id, company_id, transaction_id, document_id) DO NOTHING
                """, new { companyId, tx = linkTx.ToArray(), doc = linkDoc.ToArray(), amt = linkAmt.ToArray(), basis = linkBasis.ToArray() });
        await s.ExecuteAsync("""
            UPDATE app.bank_transactions t SET match_status = u.st, match_reason = u.reason
            FROM unnest(@ids, @sts, @reasons) AS u(id, st, reason) WHERE t.tenant_id = app.tenant_id() AND t.company_id = @companyId AND t.id = u.id
            """, new { companyId, ids = stTx.ToArray(), sts = stStatus.ToArray(), reasons = stReason.ToArray() });
        return new BankMatchSummary(txRows.Count, proposed, review, none);
    }

    internal static string? MatchText(string? remittance, string[]? endToEndIds) =>
        endToEndIds is not { Length: > 0 } ? remittance : string.Join(' ', new[] { remittance }.Concat(endToEndIds).Where(v => !string.IsNullOrEmpty(v)));

    public async Task<BankMatchSummary> RematchAsync(DbSession s, Guid companyId)
    {
        s.Context.RequireWritable(companyId, Permission.FindingsReview);
        var r = await MatchAsync(s, companyId);
        await s.AuditAsync("bank.rematched", "company", companyId.ToString(), companyId, r);
        return r;
    }
}

/// <summary>Worker side of bank statement import.</summary>
public sealed class BankImportProcessor(ObjectStorage storage)
{
    public async Task ProcessAsync(DbSession s, ClaimedJob job, Guid importId)
    {
        var companyId = job.CompanyId!.Value;
        await s.AssertFenceAsync(job);
        var imp = await s.QuerySingleOrDefaultAsync<(string Kind, string Status, Guid FileObjectId)?>(
            "SELECT kind, status, file_object_id FROM app.import_jobs WHERE company_id = @companyId AND id = @importId", new { companyId, importId })
            ?? throw new InvalidOperationException("import not found");
        if (imp.Status is "COMPLETED" or "COMPLETED_WITH_REJECTIONS" or "FAILED") return;
        await s.ExecuteAsync("UPDATE app.import_jobs SET status = 'RUNNING' WHERE company_id = @companyId AND id = @importId", new { companyId, importId });

        var bytes = await storage.ReadBytesAsync(s, companyId, imp.FileObjectId);
        BankStatementParseResult parsed;
        try
        {
            parsed = imp.Kind == "BANK_CAMT053" ? Camt053Parser.Parse(bytes) : BankNeutralCsvParser.Parse(new MemoryStream(bytes));
        }
        catch (DomainException ex)
        {
            await DocumentImportProcessor.FailAsync(s, companyId, importId, ex.Code);
            return;
        }
        var blocking = parsed.Issues.ToList();
        if (parsed.Transactions.Count == 0)
        {
            await DocumentImportProcessor.FailAsync(s, companyId, importId, blocking.FirstOrDefault()?.Code ?? "NO_BOOKED_ENTRIES");
            return;
        }

        var snapshot = Guid.CreateVersion7();
        var from = parsed.Transactions.Min(t => t.BookingDate);
        var to = parsed.Transactions.Max(t => t.BookingDate);
        await s.ExecuteAsync("""
            INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, period_from, period_to, coverage_status, coverage_reason, record_count, original_object_id,
              source_system, created_by, completed_at)
            VALUES (app.tenant_id(), @companyId, @snapshot, 'BANK', @from, @to, @cov, @reason, @count, @obj, @format, @by, now())
            """, new
        {
            companyId, snapshot, from, to, cov = blocking.Count == 0 ? "UNKNOWN" : "INCOMPLETE",
            reason = blocking.Count == 0 ? "SINGLE_ACCOUNT_STATEMENT_COMPLETENESS_NOT_DECLARED" : "ENTRIES_REJECTED",
            count = parsed.Transactions.Count, obj = imp.FileObjectId, format = parsed.Format, by = job.RequestedBy,
        });
        long inserted = 0;
        // One bank_statements row per statement (camt.053 Stmt), each with its own account; transactions reference their statement.
        foreach (var section in parsed.Statements)
        {
            var statementId = Guid.CreateVersion7();
            var iban = section.AccountIban;
            await s.ExecuteAsync("""
                INSERT INTO app.bank_statements (tenant_id, company_id, id, snapshot_id, format, account_iban_masked, account_iban_sha256, transaction_count)
                VALUES (app.tenant_id(), @companyId, @statementId, @snapshot, @format, @masked, @ibanHash, @count)
                """, new
            {
                companyId, statementId, snapshot, format = parsed.Format, masked = iban is null ? null : BankService.MaskAccount(iban),
                ibanHash = iban is null ? null : System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(iban.ToUpperInvariant())),
                count = section.Transactions.Count,
            });
            var tx = section.Transactions;
            if (tx.Count == 0) continue;
            // Reference and remittance lengths are validated by the parsers (BANK_REF_INVALID, BANK_REMITTANCE_TOO_LONG): nothing is truncated.
            inserted += await s.ExecuteAsync("""
                INSERT INTO app.bank_transactions (tenant_id, company_id, statement_id, bank_ref, booking_date, amount, currency, counterparty_name,
                  counterparty_account_masked, remittance_text, is_reversal, end_to_end_ids)
                SELECT app.tenant_id(), @companyId, @statementId, u.ref, u.d, u.amt, u.cur, u.name, u.acct, u.txt, u.rev,
                       ARRAY(SELECT jsonb_array_elements_text(u.e2e::jsonb))
                FROM unnest(@refs, @dates, @amts, @curs, @names, @accts, @txts, @revs, @e2es) AS u(ref, d, amt, cur, name, acct, txt, rev, e2e)
                ON CONFLICT (tenant_id, company_id, bank_ref, booking_date, amount, currency) DO NOTHING
                """, new
            {
                companyId, statementId,
                refs = tx.Select(t => t.ExternalRef).ToArray(),
                dates = tx.Select(t => t.BookingDate).ToArray(),
                amts = tx.Select(t => t.Amount).ToArray(),
                curs = tx.Select(t => t.Currency.Value).ToArray(),
                names = tx.Select(t => Clip(t.CounterpartyName, 200)).ToArray(),
                accts = tx.Select(t => t.CounterpartyAccount is null ? null : BankService.MaskAccount(t.CounterpartyAccount)).ToArray(),
                txts = tx.Select(t => t.RemittanceText).ToArray(),
                revs = tx.Select(t => t.Reversal).ToArray(),
                e2es = tx.Select(t => DbSession.ToJson(t.EndToEndIds ?? [])).ToArray(),
            });
        }
        var total = parsed.Transactions.Count;
        var duplicates = total - inserted;
        var rejections = blocking.Take(1000).Select(i => (object)new { row = (int?)null, code = i.Code, column = i.Path }).ToList();
        if (duplicates > 0) rejections.Add(new { row = (int?)null, code = "DUPLICATE_ENTRIES_SKIPPED", column = (string?)null, count = duplicates });
        await s.AssertFenceAsync(job);
        await BankService.MatchAsync(s, companyId);
        // rows_rejected counts every rejected entry (all issues plus skipped duplicates), even though at most 1000 issue details are kept.
        await DocumentImportProcessor.FinishAsync(s, companyId, importId, snapshot, total + blocking.Count, inserted, rejections, blocking.Count + duplicates);
    }

    private static string? Clip(string? v, int max) => v is null ? null : v.Length <= max ? v : v[..max];
}
