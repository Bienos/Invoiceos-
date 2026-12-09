# Incident response: InvoiceOS Drop One

Status: draft operational procedure (2026-12-09). It is based only on controls that exist in code. Controls that do not exist are marked
**GAP**. Contact details, on-call tooling and legal sign-off are placeholders.

## 1. Severity levels

| Sev | Definition (any one) | Examples | Response target (proposal) |
|---|---|---|---|
| **SEV1** | Confirmed or likely personal-data breach; cross-tenant exposure; an unauthorized or duplicate KSeF **production** send; compromise of the master key, sealing keys, HMAC secrets or a DB credential; audit chain verification failure | `audit_verify` returns a seq; RLS bypass; invoice sent twice | acknowledge 15 min, IC assigned immediately, kill switch decision ≤ 30 min |
| **SEV2** | A financial workflow is degraded with an unknown outcome; KSeF outage affecting issuance; jobs dead-lettering at scale; backup failure | many `SubmittedUnknown` attempts; `ksef.submit` DEAD | acknowledge 30 min |
| **SEV3** | A single tenant or feature is degraded, with no data or financial risk | one import format failing; slow lists | next business day |
| **SEV4** | Cosmetic or informational | — | backlog |

**Every suspected breach starts at SEV1** until the Incident Commander downgrades it. The 72 h clock (§6) starts at *awareness*, not
at confirmation.

## 2. Roles

| Role | Responsibility |
|---|---|
| Incident Commander (IC) | owns the timeline, decides severity, kill switches and communications |
| Operations lead | runs runbooks (docs/operations/runbooks.md): DB, jobs, gateways, restore |
| Security lead | forensics, credential and key rotation, scope of exposure |
| Data-protection contact (IOD/DPO if appointed) `[TBD]` | Art. 33/34 assessment, controller notification, UODO liaison |
| Communications | customer and status-page messages (§7 templates) |
| Scribe | timestamps in UTC, every command executed, every decision |

One person may hold several roles in a small team. The **IC and the person executing production SQL should differ** when possible
(four-eyes, consistent with the two-person rule in the product).

## 3. Containment controls that exist in code

### 3.1 Kill switches (per office, per company)
- **Company:** `POST /api/o/{officeId}/c/{companyId}/kill-switch` with body `{"on": true, "reason": "..."}`.
  Requires `OfficeSecurityManage` or `CompanySettings` on that company. Implementation: `CompanyService.SetKillSwitchAsync`
  (`src/Infrastructure/Features/Organization/OrganizationServices.cs`). Effects:
  - sets `app.companies.kill_switch` and cancels all **queued** jobs of the company (`app.cancel_company_jobs`, error code `KILL_SWITCH`);
  - running jobs fail at their next fenced commit (`app.job_assert_fence` raises `KILL_SWITCH_ACTIVE`);
  - `app.claim_jobs` no longer claims the company's jobs;
  - gateways refuse every call for the company (`app.gateway_connection_state` → `KILL_SWITCH_ACTIVE`), including credential reads;
  - API writes are blocked, reads still work (test `IT:Api/ApiOperationsTests.Kill_switch_blocks_writes_but_not_reads`). A queued
    submission never reaches the gateway (`IT:Gateways/GatewayFlowTests.Kill_switch_stops_queued_submission_before_it_reaches_the_gateway`).
- **Office:** `POST /api/o/{officeId}/kill-switch` (requires `OfficeSecurityManage`), `OfficeService.SetOfficeKillSwitchAsync`.
  Queued jobs are **not cancelled**, but `claim_jobs` skips killed offices and `job_assert_fence` and the gateways refuse. Every action
  is audited (`security.*_kill_switch_on|off`).
- **Provider-wide emergency stop (no API; operator action):** there is **no global kill switch** (GAP IR-1). Options, in order:
  1. stop the write gateway (all KSeF sends stop; `GatewayException`/`GATEWAY_NOT_CONFIGURED` paths fail closed and produce
     `SubmittedUnknown` only if a request may have left);
  2. set the office kill switch for affected offices via SQL as `invoiceos_owner` (`offices_owner` policy), and record it in the
     incident log because this bypasses the API audit trail;
  3. scale the worker to 0. Queued jobs stay queued and leases expire and are reclaimed after restart.
- In-flight external calls **cannot be recalled** (DROP-ONE). Treat them as unknown outcomes (§4).

### 3.2 Production-send gates
Production sends need **all** of the following. Removing any one stops production sends:
1. `Gateway__AllowedEnvironments` lists `PROD` (write gateway config; `src/KsefGatewayCore/GatewayOptions.cs`);
2. `Gateway__ReleaseAllowsProductionSends=true` (default `false`);
3. `app.company_settings.production_sends_enabled = true`, which needs a granted approval (`settings_prod_grant` CHECK) obtained
   through the two-person `PRODUCTION_SENDS` approval (`ApprovalWorkflow.RequestProductionSendsAsync`).
Fastest stop for all tenants: redeploy the write gateway with `Gateway__ReleaseAllowsProductionSends=false`. The DB re-check then
returns `PRODUCTION_SENDS_DISABLED_BY_RELEASE` (`app.gateway_check_submission`).

### 3.3 Access revocation
- Membership: `DELETE /api/o/{officeId}/members/{userId}`. It cascades to all company grants in the same transaction
  (`app.membership_revoke_cascade`) and takes effect on the **next request**, because context is rebuilt per request
  (`RequestScope.ContextAsync`). Jobs that user requested fail at commit with `REQUESTER_REVOKED`.
- KSeF connection: revoke via the API (`app.revoke_connection`). The epoch is bumped, the sealed credential is **deleted**, and queued
  jobs for the connection are cancelled.
- **GAP IR-2:** sessions cannot be revoked server-side. A stolen cookie remains *authenticated* until expiry (`Auth:SessionHours`,
  default 10 h). Revoking the membership makes it useless for that office. To invalidate **all** sessions platform-wide, revoke the
  Data Protection keys (runbooks §5.2), which logs out every user.
- User-level disable (`app.users.disabled_at`) has no API. Set it as `invoiceos_owner` SQL and disable the user at the IdP.

## 4. KSeF unknown outcome: never blind resubmit

Code facts (`src/Infrastructure/Features/Billing/SubmissionProcessor.cs`, `0005_billing.sql`):
- An attempt row in state `Submitting` with the job's fencing token is committed **before** the network call.
- The unique index `submission_one_open` allows only one attempt in `Submitting|SubmittedUnknown|Submitted` per invoice.
- If the response is lost or the process dies, the attempt becomes `SubmittedUnknown`, including on stale-lease takeover
  (`STALE_LEASE_BEFORE_OUTCOME`). A `ksef.reconcile_submission` job resolves it: first by element reference, then by **content-hash
  lookup**.
- `ProvedAbsent` only after a conclusive miss **and** `Platform:AbsenceProofMinutes` (default 60) since the attempt started. The invoice
  then returns to `Approved` for a **human** decision.
- After 30 reconciliation rounds the job stops with audit action `invoice.reconcile_exhausted`. The invoice stays `SubmittedUnknown`.

Procedure:
1. Do **not** reset attempt states, delete attempts, or re-enqueue `ksef.submit` for an invoice with an open attempt.
2. List the affected attempts (read-only, as an operator with a BYPASSRLS/superuser identity, or per tenant):
   ```sql
   SELECT tenant_id, company_id, invoice_id, id AS attempt_id, state, attempt_no, reconciliation_note, started_at
   FROM app.submission_attempts WHERE state IN ('Submitting','SubmittedUnknown','Submitted') ORDER BY started_at;
   ```
3. If reconciliation is exhausted or the gateway was down, **GAP IR-3**: there is no API to re-trigger reconciliation. Until one exists,
   re-enqueue a reconcile job (idempotency key with a new round suffix) as `invoiceos_owner`. This SQL has **not been exercised by a
   test**, so run it under four-eyes:
   ```sql
   INSERT INTO app.jobs (tenant_id, company_id, kind, payload, idempotency_key, max_attempts, connection_id, connection_epoch)
   SELECT a.tenant_id, a.company_id, 'ksef.reconcile_submission',
          jsonb_build_object('invoiceId', a.invoice_id, 'attemptId', a.id, 'round', 0),
          'reconcile:' || replace(a.id::text,'-','') || ':manual-' || to_char(now(),'YYYYMMDDHH24MI'), 5, j.connection_id, c.revocation_epoch
   FROM app.submission_attempts a
   JOIN app.jobs j ON j.id = a.job_id                      -- the ksef.submit job that created the attempt carries the write connection
   JOIN app.connections c ON c.tenant_id = a.tenant_id AND c.company_id = a.company_id AND c.id = j.connection_id
   WHERE a.id = '<attempt>' AND a.state IN ('Submitted','SubmittedUnknown');
   ```
   If the connection was revoked, the current epoch is used. The gateway then still refuses on status (`CONNECTION_REVOKED`), which
   is the correct fail-closed result. Reconciliation needs a working read path to KSeF.
   `[OPS: payload properties are camelCase because JobQueue serializes with JsonSerializerDefaults.Web. Verify against a DEMO tenant
   before first real use. Replace this with an API endpoint (IR-3).]`
4. If KSeF itself is unavailable, declare the outage (runbooks §7) instead of resending.
5. Record every KSeF number found and every `ProvedAbsent` decision in the incident log.

## 5. Breach handling workflow (personal data)

Legal basis for timelines: GDPR Art. 33(1). The controller notifies the supervisory authority "without undue delay and, where feasible,
not later than 72 hours after having become aware of it", unless the breach is unlikely to result in a risk. Art. 33(2): the processor
notifies the controller without undue delay. Art. 34: communication to data subjects when high risk.
Source: Regulation (EU) 2016/679, https://eur-lex.europa.eu/eli/reg/2016/679/oj (Art. 33, 34).
In Poland the supervisory authority is the Prezes Urzędu Ochrony Danych Osobowych (UODO), https://uodo.gov.pl. Verify the current
notification channel and form there at the time of the incident. Do not rely on this document for it.

InvoiceOS is a **processor** for client data (see docs/privacy/dpa-draft.md, pending legal review). Therefore:

| T+ | Step | Owner |
|---|---|---|
| 0 | Awareness. Open incident, SEV1, start UTC timeline | whoever detects |
| ≤ 1 h | Contain: kill switch(es), revoke credentials/memberships/connections, stop write gateway if sends are involved | IC + Ops |
| ≤ 4 h | Scope: which offices/companies, which tables (docs/privacy/data-inventory-and-retention.md), time window. Preserve evidence: `audit_verify` result per affected tenant, audit CSV export, DB snapshot (do not restore over evidence) | Security |
| ≤ 24 h (proposal; DPA §7) | **Notify each affected controller (office)** with the §7.2 template. Include known facts, unknowns and next update time | DPO + IC |
| ≤ 72 h from controller's awareness | The controller notifies UODO (Art. 33). InvoiceOS supports it with facts. If InvoiceOS is a controller for its own data (staff accounts, billing), **InvoiceOS notifies UODO itself** `[LEGAL: confirm]` | Controller / DPO |
| as required | Data-subject communication (Art. 34), when the controller decides | Controller |
| ≤ 5 days | Post-incident review, corrective actions, update threat model | IC |

Document every breach, including ones not notified (Art. 33(5)).

## 6. Evidence and forensics checklist
- `POST /api/o/{officeId}/audit/verify` for every affected office. Record `firstBrokenSeq`, `entries`, `verifiedAt`.
- `GET /api/o/{officeId}/audit/export?from=…&to=…` (≤ 366 days per call).
- Snapshot the DB (platform) and blob storage **before** any remediation SQL.
- Application logs: job ids, kinds, error codes and trace ids only. There are no payloads, so correlate via ids.
- Gateway logs: rejected HMAC requests (`Rejected unauthenticated gateway request on {Path}`).
- **GAP IR-4:** no centralized log shipping, retention or tamper protection is configured in the repository.

## 7. Communication templates

### 7.1 Internal kickoff (chat/bridge)
```
[SEV{n}] {short title} | IC: {name} | Started {UTC}
Impact: {offices/companies/features}   Data at risk: {yes/no/unknown}   KSeF sends affected: {yes/no/unknown}
Containment so far: {kill switch / gateway stopped / ...}
Next update: {UTC}
```

### 7.2 Notification to a controller (office) — PL
```
Temat: [InvoiceOS] Zgłoszenie incydentu bezpieczeństwa / naruszenia ochrony danych — {ID}

Szanowni Państwo,
informujemy, że w dniu {data, godzina UTC} stwierdziliśmy incydent dotyczący usługi InvoiceOS, który {może dotyczyć / dotyczy}
danych przetwarzanych w Państwa imieniu (umowa powierzenia z dnia {…}).
- Charakter zdarzenia: {opis}
- Kategorie i przybliżona liczba osób / rekordów: {…/ ustalana}
- Możliwe konsekwencje: {…}
- Podjęte działania: {np. włączono wyłącznik awaryjny dla firm …, unieważniono dostęp …}
- Informacje jeszcze nieustalone: {…}
- Kontakt: {imię, e-mail, telefon}
Kolejną informację przekażemy do {data, godzina}. Zgodnie z art. 33 RODO decyzja o zgłoszeniu do Prezesa UODO należy do Administratora;
udostępnimy wszystkie informacje potrzebne do zgłoszenia.
```
`[LEGAL: review wording before first use.]`

### 7.3 Status page / customers — KSeF outage or degraded sends — PL
```
{UTC} — Wysyłka faktur do KSeF jest wstrzymana / opóźniona. Faktury zatwierdzone pozostają w kolejce; faktury o nieznanym wyniku
wysyłki są uzgadniane z KSeF i NIE są wysyłane ponownie automatycznie. Następna aktualizacja: {…}.
```

### 7.4 Resolution
```
{UTC} — Incydent {ID} zakończony. Przyczyna: {…}. Skutki: {…}. Działania naprawcze: {…}. Raport poincydentalny: {link}.
```

## 8. Gaps (incident response)
| Id | Gap |
|---|---|
| IR-1 | No provider-wide kill switch or API for operators. Containment for all tenants requires stopping processes or raw SQL. |
| IR-2 | No server-side session revocation per user (only membership revocation, or a global logout via key revocation). |
| IR-3 | No API to re-run reconciliation for `SubmittedUnknown` invoices after `invoice.reconcile_exhausted`. |
| IR-4 | No alerting, log shipping or paging integration in the repo (see docs/operations/observability.md). |
| IR-5 | Office kill switch does not cancel queued jobs (company kill switch does). The jobs resume when it is turned off. This is intended, but confirm before turning it off. |
