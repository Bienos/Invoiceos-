using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Common;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Commercial;
using InvoiceOS.Infrastructure.Gateways;
using InvoiceOS.Infrastructure.Jobs;
using InvoiceOS.Infrastructure.Storage;
using InvoiceOS.KsefContracts;

namespace InvoiceOS.Infrastructure.Features.Billing;

public sealed record ReconcilePayload(Guid InvoiceId, Guid AttemptId, int Round);
public sealed record UpoPayload(Guid InvoiceId, Guid AttemptId, int Round);

/// <summary>Reconciliation policy. <see cref="AbsenceProofDelay"/>: minimum time after an attempt started before a conclusive "not found" in
/// KSeF counts as proof of absence (KSeF registers invoices asynchronously). Default 60 minutes — a deliberate, documented policy value.</summary>
public sealed record SubmissionPolicy(TimeSpan AbsenceProofDelay);

/// <summary>
/// Worker side of KSeF issuance. The attempt row (state Submitting, fencing token) is committed BEFORE the network call; the gateway re-checks it
/// together with the approval hash. Any failure after the request may have left the process is recorded as SubmittedUnknown and reconciled
/// (status by element reference, then lookup by content hash) — never blindly resent. Exactly-once across KSeF is not claimed: duplicates are
/// prevented by the single-open-attempt constraint and by reconciliation before any new attempt.
/// </summary>
public sealed class SubmissionProcessor(Db worker, IKsefWriteGatewayClient gateway, ObjectStorage storage, TimeProvider time, SubmissionPolicy policy)
{
    public const string ReconcileJobKind = "ksef.reconcile_submission";
    public const int MaxReconcileRounds = 30;
    public const string FetchUpoJobKind = "ksef.fetch_upo";
    /// <summary>Back-off 1, 2, 4 … min capped at 6 h; 12 rounds ≈ 1.5 days before a person is asked to look.</summary>
    public const int MaxUpoRounds = 12;

    internal static TimeSpan UpoDelay(int round) => TimeSpan.FromSeconds(Math.Min(21600, 60 * Math.Pow(2, Math.Min(round, 10))));

    /// <summary>Downloads a UPO that was not available when the invoice was accepted. Never changes the invoice's status or KSeF number:
    /// the only write is attaching the UPO object to an accepted invoice that has none.</summary>
    public async Task<Outcome> FetchUpoAsync(AccessContext ctx, ClaimedJob job, CancellationToken ct)
    {
        var companyId = job.CompanyId ?? throw new InvalidOperationException("Company job without company.");
        var p = job.PayloadAs<UpoPayload>();
        var a = await worker.RunAsync(ctx, async s =>
        {
            await s.AssertFenceAsync(job);
            return await s.QuerySingleOrDefaultAsync<(string State, string? Element, string? Session, string? Ksef, Guid? Upo)?>("""
                SELECT a.state, a.element_reference, ks.reference_number, a.ksef_number, i.upo_object_id
                FROM app.submission_attempts a JOIN app.invoices i ON i.tenant_id = a.tenant_id AND i.company_id = a.company_id AND i.id = a.invoice_id
                LEFT JOIN app.ksef_sessions ks ON ks.tenant_id = a.tenant_id AND ks.company_id = a.company_id AND ks.id = a.session_id
                WHERE a.company_id = @companyId AND a.id = @attempt AND a.invoice_id = @invoice
                """, new { companyId, attempt = p.AttemptId, invoice = p.InvoiceId });
        }, ct);
        if (a is null || a.Value.State != "Accepted") return new Outcome("NOT_ACCEPTED", null);
        if (a.Value.Upo is not null) return new Outcome("ALREADY_PRESENT", null);
        if (a.Value.Element is null || a.Value.Session is null) return new Outcome("NO_SESSION_REFERENCE", null);

        var connRef = new ConnectionRef(job.TenantId, companyId, job.ConnectionId!.Value, job.ConnectionEpoch ?? 0);
        var st = await gateway.StatusAsync(new SubmissionStatusRequest(connRef, a.Value.Session, a.Value.Element), ct);
        // Only a UPO for the same accepted invoice counts; a different KSeF number is never attached.
        var upo = st.Status == "ACCEPTED" && st.KsefNumber == a.Value.Ksef ? st.UpoXmlBase64 : null;

        return await worker.RunAsync(ctx, async s =>
        {
            await s.AssertFenceAsync(job);
            if (upo is null)
            {
                if (p.Round + 1 >= MaxUpoRounds)
                {
                    await s.AuditAsync("invoice.upo_missing", "invoice", p.InvoiceId.ToString(), companyId, new { attempt = p.AttemptId, rounds = p.Round + 1 });
                    return new Outcome("UPO_MISSING_HUMAN", null);
                }
                await s.EnqueueAsync(new JobRequest(FetchUpoJobKind, $"upo:{p.AttemptId:N}:{p.Round + 1}", companyId, p with { Round = p.Round + 1 },
                    RunAfter: time.GetUtcNow().Add(UpoDelay(p.Round + 1)), MaxAttempts: 5, RequestedBy: job.RequestedBy, ConnectionId: job.ConnectionId, ConnectionEpoch: job.ConnectionEpoch));
                return new Outcome("UPO_PENDING", null);
            }
            var obj = (await storage.PutBytesAsync(s, companyId, "UPO", "application/xml", Convert.FromBase64String(upo))).Id;
            var n = await s.ExecuteAsync("""
                UPDATE app.invoices SET upo_object_id = @obj, updated_at = now(), row_version = row_version + 1
                WHERE company_id = @companyId AND id = @id AND status = 'Accepted' AND upo_object_id IS NULL
                """, new { companyId, id = p.InvoiceId, obj });
            if (n == 1) await s.AuditAsync("invoice.upo_received", "invoice", p.InvoiceId.ToString(), companyId, new { attempt = p.AttemptId, round = p.Round });
            return new Outcome(n == 1 ? "UPO_STORED" : "ALREADY_PRESENT", null);
        }, ct);
    }

    public sealed record Outcome(string Result, TimeSpan? RetryAfter);

    public async Task<Outcome> SubmitAsync(AccessContext ctx, ClaimedJob job, CancellationToken ct)
    {
        var companyId = job.CompanyId!.Value;
        var p = job.PayloadAs<SubmitPayload>();

        // 1. Create the attempt (durable) — or stop if the invoice is no longer in a sendable state.
        var attempt = await worker.RunAsync(ctx, async s =>
        {
            await s.AssertFenceAsync(job);
            var inv = await s.QuerySingleOrDefaultAsync<(string Status, int Version, string? Env)?>(
                "SELECT status, current_version, ksef_environment FROM app.invoices WHERE company_id = @companyId AND id = @id FOR UPDATE", new { companyId, id = p.InvoiceId });
            if (inv is null || inv.Value.Version != p.Version) return ((Guid, byte[])?)null;
            var open = await s.QuerySingleOrDefaultAsync<(Guid Id, string State, long? Token)?>(
                "SELECT id, state, fencing_token FROM app.submission_attempts WHERE company_id = @companyId AND invoice_id = @id AND state IN ('Submitting','SubmittedUnknown','Submitted')",
                new { companyId, id = p.InvoiceId });
            if (open is { State: "Submitting" } stale && stale.Token != job.FencingToken)
            {
                // A previous lease created this attempt and died before recording the outcome: the request may have reached KSeF.
                // Never resend; reconcile instead.
                await s.ExecuteAsync(
                    "UPDATE app.submission_attempts SET state = 'SubmittedUnknown', reconciliation_note = 'STALE_LEASE_BEFORE_OUTCOME' WHERE company_id = @companyId AND id = @attempt",
                    new { companyId, attempt = stale.Id });
                await s.ExecuteAsync(
                    "UPDATE app.invoices SET status = 'SubmittedUnknown', updated_at = now(), row_version = row_version + 1 WHERE company_id = @companyId AND id = @id AND status = 'Submitting'",
                    new { companyId, id = p.InvoiceId });
                await s.EnqueueAsync(new JobRequest(ReconcileJobKind, $"reconcile:{stale.Id:N}:0", companyId, new ReconcilePayload(p.InvoiceId, stale.Id, 0),
                    RunAfter: time.GetUtcNow().AddSeconds(30), MaxAttempts: 5, RequestedBy: job.RequestedBy, ConnectionId: job.ConnectionId, ConnectionEpoch: job.ConnectionEpoch));
                await s.AuditAsync("invoice.submission_stale_attempt", "invoice", p.InvoiceId.ToString(), companyId, new { attempt = stale.Id });
                return null;
            }
            if (open is not null || inv.Value.Status is not (InvoiceStatus.Queued or InvoiceStatus.OfflineIssued)) return null;
            var no = await s.ExecuteScalarAsync<int>("SELECT coalesce(max(attempt_no), 0) + 1 FROM app.submission_attempts WHERE company_id = @companyId AND invoice_id = @id",
                new { companyId, id = p.InvoiceId });
            var attemptId = Guid.CreateVersion7();
            await s.ExecuteAsync("""
                INSERT INTO app.submission_attempts (tenant_id, company_id, id, invoice_id, version, xml_sha256, attempt_no, state, job_id, fencing_token)
                VALUES (app.tenant_id(), @companyId, @attemptId, @id, @v, @sha, @no, 'Submitting', @job, @token)
                """, new { companyId, attemptId, id = p.InvoiceId, v = p.Version, sha = p.XmlSha256, no, job = job.Id, token = job.FencingToken });
            if (inv.Value.Status == InvoiceStatus.Queued)
                await s.ExecuteAsync("UPDATE app.invoices SET status = 'Submitting', updated_at = now(), row_version = row_version + 1 WHERE company_id = @companyId AND id = @id",
                    new { companyId, id = p.InvoiceId });
            var objId = await s.QuerySingleAsync<Guid>("SELECT xml_object_id FROM app.invoice_versions WHERE company_id = @companyId AND invoice_id = @id AND version = @v",
                new { companyId, id = p.InvoiceId, v = p.Version });
            var xml = await storage.ReadBytesAsync(s, companyId, objId);
            if (!string.Equals(Hashing.Sha256Hex(xml), p.XmlSha256, StringComparison.Ordinal)) throw new InvalidOperationException("XML_HASH_MISMATCH");
            return (attemptId, xml);
        }, ct);
        if (attempt is null) return new Outcome("NOT_SENDABLE", null);
        var (attemptIdValue, xmlBytes) = attempt.Value;

        // 2. Send through the write gateway.
        SubmitInvoiceResponse? res = null;
        GatewayException? failure = null;
        try
        {
            res = await gateway.SubmitAsync(new SubmitInvoiceRequest(new ConnectionRef(job.TenantId, companyId, job.ConnectionId!.Value, job.ConnectionEpoch ?? 0),
                p.InvoiceId, attemptIdValue, job.FencingToken, Convert.ToBase64String(xmlBytes), p.XmlSha256, p.Offline, $"{p.InvoiceId:N}:{p.Version}:{p.XmlSha256}"), ct);
        }
        catch (GatewayException ex)
        {
            failure = ex;
        }

        // 3. Record the outcome. Unknown → reconcile; definite pre-send refusal → Failed (safe to retry after fixing the cause).
        return await worker.RunAsync(ctx, async s =>
        {
            string state, invoiceStatus;
            if (res is not null)
            {
                (state, invoiceStatus) = res.Outcome switch
                {
                    "SENT" => ("Submitted", InvoiceStatus.Submitted),
                    "REJECTED" => ("Rejected", InvoiceStatus.Rejected),
                    _ => ("SubmittedUnknown", InvoiceStatus.SubmittedUnknown),
                };
            }
            else if (failure!.OutcomeUnknown)
            {
                (state, invoiceStatus) = ("SubmittedUnknown", InvoiceStatus.SubmittedUnknown);
            }
            else
            {
                (state, invoiceStatus) = ("Failed", InvoiceStatus.Failed);
            }
            Guid? sessionId = null;
            if (res?.SessionReference is { Length: > 0 } sessionRef)
                sessionId = await s.ExecuteScalarAsync<Guid>("""
                    INSERT INTO app.ksef_sessions (tenant_id, company_id, connection_id, environment, kind, reference_number, status, document_count, opened_at)
                    SELECT app.tenant_id(), @companyId, @conn, i.ksef_environment, 'INTERACTIVE', @sessionRef, 'OPEN', 1, now()
                    FROM app.invoices i WHERE i.company_id = @companyId AND i.id = @id
                    ON CONFLICT (tenant_id, company_id, environment, reference_number) WHERE reference_number IS NOT NULL
                    DO UPDATE SET document_count = app.ksef_sessions.document_count + 1
                    RETURNING id
                    """, new { companyId, conn = job.ConnectionId, sessionRef, id = p.InvoiceId });
            await s.ExecuteAsync("""
                UPDATE app.submission_attempts SET state = @state, element_reference = @el, session_id = coalesce(@sessionId, session_id), status_code = @code, status_description = left(@desc, 500),
                  outcome_known = @known, finished_at = CASE WHEN @known THEN now() END
                WHERE company_id = @companyId AND id = @attemptId
                """, new
            {
                companyId, attemptId = attemptIdValue, state, el = res?.ElementReference, sessionId, code = res?.StatusCode,
                desc = res?.StatusDescription ?? failure?.Code, known = state is "Rejected" or "Failed",
            });
            await s.ExecuteAsync("UPDATE app.invoices SET status = @st, updated_at = now(), row_version = row_version + 1 WHERE company_id = @companyId AND id = @id",
                new { companyId, id = p.InvoiceId, st = invoiceStatus });
            if (state is "Submitted" or "SubmittedUnknown")
                await s.EnqueueAsync(new JobRequest(ReconcileJobKind, $"reconcile:{attemptIdValue:N}:0", companyId, new ReconcilePayload(p.InvoiceId, attemptIdValue, 0),
                    RunAfter: time.GetUtcNow().AddSeconds(state == "Submitted" ? 5 : 30), MaxAttempts: 5, RequestedBy: job.RequestedBy,
                    ConnectionId: job.ConnectionId, ConnectionEpoch: job.ConnectionEpoch));
            await s.AuditAsync("invoice.submission_" + state.ToLowerInvariant(), "invoice", p.InvoiceId.ToString(), companyId, new { attempt = attemptIdValue, code = failure?.Code });
            return new Outcome(state, null);
        }, ct);
    }

    /// <summary>Resolves Submitted/SubmittedUnknown attempts: status by element reference; without one, lookup by content hash. A conclusive
    /// "not found" marks the attempt ProvedAbsent and returns the invoice to Approved so a person may decide to resend.</summary>
    public async Task<Outcome> ReconcileAsync(AccessContext ctx, ClaimedJob job, CancellationToken ct)
    {
        var companyId = job.CompanyId!.Value;
        var p = job.PayloadAs<ReconcilePayload>();
        var a = await worker.RunAsync(ctx, async s =>
        {
            await s.AssertFenceAsync(job);
            return await s.QuerySingleOrDefaultAsync<(string State, string? Element, string? Session, string Sha, DateOnly? IssueDate, string Nip, DateTimeOffset StartedAt)?>("""
                SELECT a.state, a.element_reference, ks.reference_number, a.xml_sha256, i.issue_date, c.nip, a.started_at
                FROM app.submission_attempts a JOIN app.invoices i ON i.tenant_id = a.tenant_id AND i.company_id = a.company_id AND i.id = a.invoice_id
                JOIN app.companies c ON c.tenant_id = a.tenant_id AND c.id = a.company_id
                LEFT JOIN app.ksef_sessions ks ON ks.tenant_id = a.tenant_id AND ks.company_id = a.company_id AND ks.id = a.session_id
                WHERE a.company_id = @companyId AND a.id = @attempt
                """, new { companyId, attempt = p.AttemptId });
        }, ct);
        if (a is null || a.Value.State is not ("Submitted" or "SubmittedUnknown")) return new Outcome("NOTHING_TO_RECONCILE", null);
        var connRef = new ConnectionRef(job.TenantId, companyId, job.ConnectionId!.Value, job.ConnectionEpoch ?? 0);

        string? ksefNumber = null, upo = null, newState = null, note = null;
        int? code = null; string? desc = null;
        var byHash = a.Value.Element is null;
        if (a.Value.Element is not null)
        {
            var st = await gateway.StatusAsync(new SubmissionStatusRequest(connRef, a.Value.Session ?? "", a.Value.Element), ct);
            code = st.StatusCode; desc = st.StatusDescription;
            switch (st.Status)
            {
                case "ACCEPTED": newState = "Accepted"; ksefNumber = st.KsefNumber; upo = st.UpoXmlBase64; break;
                case "REJECTED": newState = "Rejected"; break;
                // Unknown element or duplicate: the content may already be registered under another reference — look it up by hash.
                case "UNKNOWN": byHash = true; break;
            }
        }
        if (byHash)
        {
            var day = a.Value.IssueDate ?? DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            var from = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var lookup = await gateway.LookupByHashAsync(new LookupByHashRequest(connRef, a.Value.Sha, from, from.AddDays(3), a.Value.Nip), ct);
            if (lookup.Found) { newState = "Accepted"; ksefNumber = lookup.KsefNumber; note = "FOUND_BY_HASH"; }
            else if (lookup.Conclusive && time.GetUtcNow() - a.Value.StartedAt >= policy.AbsenceProofDelay)
            {
                newState = "ProvedAbsent"; note = "NOT_FOUND_BY_HASH:" + lookup.Reason;
            }
            // KSeF registers invoices asynchronously: a miss shortly after the attempt is not proof of absence.
            else note = (lookup.Conclusive ? "NOT_FOUND_YET:" : "LOOKUP_INCONCLUSIVE:") + lookup.Reason;
        }

        return await worker.RunAsync(ctx, async s =>
        {
            await s.AssertFenceAsync(job);
            if (newState is null)
            {
                await s.ExecuteAsync("UPDATE app.submission_attempts SET reconciliation_note = left(@note, 500), status_code = coalesce(@code, status_code) WHERE company_id = @companyId AND id = @id",
                    new { companyId, id = p.AttemptId, note = note ?? "PROCESSING", code });
                if (p.Round + 1 >= MaxReconcileRounds)
                {
                    await s.AuditAsync("invoice.reconcile_exhausted", "invoice", p.InvoiceId.ToString(), companyId);
                    return new Outcome("RECONCILE_REQUIRED_HUMAN", null);
                }
                var delay = TimeSpan.FromSeconds(Math.Min(3600, 15 * Math.Pow(2, Math.Min(p.Round, 8))));
                await s.EnqueueAsync(new JobRequest(ReconcileJobKind, $"reconcile:{p.AttemptId:N}:{p.Round + 1}", companyId, p with { Round = p.Round + 1 },
                    RunAfter: time.GetUtcNow().Add(delay), MaxAttempts: 5, RequestedBy: job.RequestedBy, ConnectionId: job.ConnectionId, ConnectionEpoch: job.ConnectionEpoch));
                return new Outcome("PENDING", null);
            }
            Guid? upoObj = null;
            if (upo is not null) upoObj = (await storage.PutBytesAsync(s, companyId, "UPO", "application/xml", Convert.FromBase64String(upo))).Id;
            await s.ExecuteAsync("""
                UPDATE app.submission_attempts SET state = @state, ksef_number = @ksef, status_code = coalesce(@code, status_code), status_description = coalesce(left(@desc, 500), status_description),
                  outcome_known = true, reconciliation_note = left(@note, 500), finished_at = now()
                WHERE company_id = @companyId AND id = @id
                """, new { companyId, id = p.AttemptId, state = newState, ksef = ksefNumber, code, desc, note });
            var invStatus = newState switch { "Accepted" => InvoiceStatus.Accepted, "Rejected" => InvoiceStatus.Rejected, _ => InvoiceStatus.Approved };
            await s.ExecuteAsync("""
                UPDATE app.invoices SET status = @st, ksef_number = coalesce(@ksef, ksef_number), upo_object_id = coalesce(@upo, upo_object_id),
                  accepted_at = CASE WHEN @st = 'Accepted' THEN now() ELSE accepted_at END, updated_at = now(), row_version = row_version + 1
                WHERE company_id = @companyId AND id = @id
                """, new { companyId, id = p.InvoiceId, st = invStatus, ksef = ksefNumber, upo = upoObj });
            if (newState == "Accepted")
            {
                await SubscriptionService.RecordUsageAsync(s, time.GetUtcNow(), invoices: 1);
                await Organization.OfficeService.MarkStepAsync(s, "first_invoice");
            }
            // Accepted without a UPO (not downloadable yet): fetch it later instead of leaving the invoice without proof of receipt.
            if (newState == "Accepted" && upoObj is null && a.Value.Element is not null && a.Value.Session is not null)
                await s.EnqueueAsync(new JobRequest(FetchUpoJobKind, $"upo:{p.AttemptId:N}:0", companyId, new UpoPayload(p.InvoiceId, p.AttemptId, 0),
                    RunAfter: time.GetUtcNow().Add(UpoDelay(0)), MaxAttempts: 5, RequestedBy: job.RequestedBy, ConnectionId: job.ConnectionId, ConnectionEpoch: job.ConnectionEpoch));
            await s.AuditAsync("invoice.ksef_" + newState.ToLowerInvariant(), "invoice", p.InvoiceId.ToString(), companyId, new { attempt = p.AttemptId, code });
            return new Outcome(newState, null);
        }, ct);
    }
}
