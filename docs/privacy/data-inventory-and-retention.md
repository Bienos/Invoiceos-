# Data inventory, lawful basis and retention: Drop One

Status: **DRAFT for legal, tax and data-protection review (2026-12-09).** Nothing in this document is a legal conclusion.
Lawful bases are placeholders. Retention periods are **configurable proposals marked "requires legal/tax review"**. This document
does not state Polish tax or accounting record-retention rules as fact. The reviewer must set them from official sources.

Roles (proposed, to be confirmed by counsel):
- The **office (biuro rachunkowe) or finance team** is the controller (administrator) of its clients' data.
- **InvoiceOS** is the processor (podmiot przetwarzający) for that data (see docs/privacy/dpa-draft.md).
- InvoiceOS is likely the controller for its own account, billing and security data. **Requires legal review.**

## 1. Categories

- **PD**: personal data under GDPR (RODO). This includes sole-trader (JDG) names and NIPs, which can identify a natural person.
- **FIN**: financial or tax data (invoices, amounts, bank transactions).
- **SEC**: security material (credentials, keys, hashes).
- **OPS**: operational metadata.

Tables were taken from `src/Infrastructure/Database/Migrations/*.sql`, migrations 0001–0016.

## 2. Inventory per table

| Table (schema `app` unless noted) | Content | Categories | Data subjects | Proposed lawful basis (placeholder) | Retention proposal (configurable, **requires legal/tax review**) | Deletion / export mechanism that exists in code |
|---|---|---|---|---|---|---|
| `users` | OIDC issuer/subject, e-mail, display name, `disabled_at` | PD | office staff | [LEGAL: Art. 6(1)(b) contract with the office / (f)] | while any membership exists + [X months] | **None.** No API disables or erases a user; `disabled_at` is only read. Upserted at every sign-in (`app.upsert_user`). |
| `memberships`, `company_grants`, `invitations` | role, status, who granted or revoked; invitation e-mail and token **hash** (`token_sha256`) | PD, OPS | office staff, invitees | [LEGAL] | membership history: [align with audit retention]; open invitations: expiry (set at creation) | Revocation (`DELETE /members/{id}`, `/invitations/{id}`) sets status; nothing is deleted. Rows are retained by design. |
| `offices` | name, optional NIP, kill switch, `offboarding_requested_at`, `retention_until` | FIN/OPS (PD if JDG) | office | [LEGAL] | contract + [X] | **Columns `offboarding_requested_at` and `retention_until` are never written or read by code** (gap R-1). |
| `companies`, `company_settings` | client company name, NIP, seller address, bank account (seller profile), settings | FIN, PD (JDG) | client companies, sole traders | [LEGAL: processor on behalf of office] | [requires legal/tax review] | Archive (`POST /c/{id}/archive` sets `archived_at`). No deletion. |
| `connections` | KSeF connection metadata: context NIP, auth method, fingerprint, status, epoch | FIN, SEC(meta) | client companies | [LEGAL] | while active + [X] | Revoke (`app.revoke_connection`, `0008_connections.sql`): status REVOKED, epoch+1. |
| `connection_secrets` | gateway-sealed KSeF token/certificate ciphertext | SEC | client companies | [LEGAL] | until revocation | **Deleted on revocation** (`DELETE` in `app.revoke_connection`). This is the only hard delete of tenant data in the code. |
| `source_snapshots` | acquisition metadata, coverage, manifests | FIN/OPS | n/a | [LEGAL] | same as documents | none |
| `documents` | normalized invoice header: issuer/buyer NIP and name, amounts, dates, full `normalized` JSON with provenance; `legal_hold` | FIN, PD (JDG names/NIPs, possibly persons in line text) | counterparties | [LEGAL / TAX: requires review] | **[requires legal/tax review]**; proposal: configurable per office, default = statutory period confirmed by tax adviser + buffer | **Immutable.** Trigger `documents_immutable` rejects UPDATE (except `legal_hold`) and DELETE "only via retention procedure". **No retention procedure exists** (gap R-2). Exports: `DOCUMENTS_CSV`, `OFFBOARDING`. |
| `objects` + blob store | encrypted originals (KSeF XML, uploads, bank files, invoices, UPO, exports, PDFs); `legal_hold`, `retention_until` | FIN, PD | counterparties | [LEGAL / TAX] | as documents; exports: see `data_exports` | **Immutable** (`objects_immutable`; only `legal_hold`/`retention_until` may change). `retention_until` is never written by code. `IBlobStore.DeleteAsync` is used only by office erasure, export expiry and re-encryption; on AWS a deleted blob stays recoverable as a noncurrent S3 version for `object_store_noncurrent_version_days` (default 35) and is then expired. Crypto-shred via `tenant_keys.status='DESTROYED'` is honoured on read and set by the worker for retired keys no live object uses (migration 0032, grace-gated). Re-encryption after a key rotation may change only `storage_key`/`key_id`. |
| `ksef_sync_cursors`, `ksef_export_runs`, `import_jobs` | sync state, import job metadata | OPS | n/a | [LEGAL] | [X months] | none |
| `gw.export_operations`, `gw.export_pages` | sealed unpacked KSeF export payloads (read gateway) | FIN, PD | counterparties | [LEGAL] | **24 h** (`Gateway:ExportRetentionHours`, default 24) | **Purged** by `gw.purge_expired_exports()` every 10 min (`ExportPurger` in `GatewayApp.cs`). |
| `gw.write_sessions`, `gw.write_sends` | KSeF session refs and send ledger | FIN/OPS | n/a | [LEGAL] | [requires review: evidence of submission] | none |
| `sim.*` | InvoiceOS DEMO simulator data (synthetic only) | none (synthetic) | n/a | n/a | n/a | none |
| `recon_runs`, `findings`, `finding_events`, `finding_document_links`, `month_end_reports` | reconciliation evidence, reviewer comments/reasons | FIN, PD (reviewer ids; comments may contain names) | staff, counterparties | [LEGAL] | [requires review] | `finding_events` append-only (`reject_mutation`). Export `FINDINGS_CSV`. |
| `bank_statements`, `bank_transactions`, `payment_links` | masked IBAN, counterparty name, **masked** counterparty account, remittance text (≤1000 chars), amounts | FIN, PD (payer names, remittance text) | payers/payees (natural persons possible) | [LEGAL] | [requires review] | none. Note: the IBAN is stored masked only (`account_iban_masked`); the unsalted SHA-256 column was dropped by migration 0031 (finding R-6 fixed). |
| `chart_versions`, `chart_accounts`, `rule_sets`, `rule_simulations`, `approvals`, `posting_proposals`, `erp_exports`, `ai_suggestions` | accounting configuration, proposals, approvals (approver ids), AI suggestion metadata (input **hash**, not text) | FIN, PD (approver ids) | staff | [LEGAL] | [requires review] | none |
| `customers`, `catalog_items`, `number_series*`, `recurring_*`, `invoices`, `invoice_versions`, `invoice_approvals`, `ksef_sessions`, `submission_attempts` | billing master data: customer name, NIP, address, **e-mail**; issued invoices and versions; KSeF numbers, UPO refs | FIN, PD (customer contacts, JDG) | customers of client companies | [LEGAL / TAX] | **[requires legal/tax review]** | `invoice_versions` append-only. Export `INVOICE_XML_ZIP`, `OFFBOARDING`. `customers.active` flag only. |
| `subscriptions`, `usage_monthly`, `onboarding_steps` | plan, status, provider refs (no card data) | OPS, contract | office | [LEGAL: InvoiceOS as controller?] | contract + [X] | none |
| `payment_webhook_events` | provider event id/type, tenant id, payload **hash**, outcome | OPS | office | [LEGAL] | proposal [90 days] | none |
| `telemetry_daily` | day + metric + count only (no tenant, user or amounts; CHECK-constrained metric list; activation milestones and the weekly-active gauge since 0033, `support_request` count since 0035, derived from per-office `onboarding_steps` rows that stay tenant-scoped) | aggregate, non-personal (to confirm) | none | [LEGAL: likely not PD] | [X] | none |
| `support_requests` | category, optional company, subject and **free-text message** written by a member, operator answer and operator name, read/answer timestamps | PD (requester id, operator name; free text may contain anything the member types) | staff, possibly third parties named in text | [LEGAL: contract performance] | [requires review]; currently life of the office | RLS: own requests, office scope sees all; operator reads audited in the office's chain; erased with the office (0030). UI warns against pasting sensitive data. Not in data exports yet. |
| `data_exports` | export requests, requester id, expiry | OPS | staff | [LEGAL] | export object: **7 days** (`DataExportService.Retention`) | `app.expire_data_exports()` (worker scheduler) marks rows `EXPIRED`. **The encrypted export object stays in `objects` and blob storage indefinitely** (gap R-4). |
| `audit_log`, `audit_heads` | actor user id, action, object ids, allowlisted details (NIP/IBAN-like values rejected by `AuditDetails.EnsureSafe`) | PD (actor ids), SEC | staff | [LEGAL: Art. 6(1)(c)/(f) security and accountability] | [requires review]; must be ≥ the retention of the records it attests | Append-only (`reject_mutation`, no UPDATE/DELETE/TRUNCATE). Streamed CSV export (`GET /audit/export`, ≤366 days per request). No deletion possible without a superuser (by design). |
| `tenant_keys` | wrapped per-tenant data keys | SEC | n/a | n/a | life of tenant data | none (see crypto-shred gap) |
| `dataprotection_keys` | master-key-encrypted ASP.NET Data Protection keys | SEC | n/a | n/a | framework rotation (90 days); old keys kept for decryption | append-only for the API role |
| `jobs`, `job_fairness` | job metadata; payload ≤16 KiB JSON (ids only by convention), error codes | OPS | n/a | [LEGAL] | proposal [30 days after finish] | **No cleanup**: finished jobs accumulate (gap R-5). |
| `outage_declarations` | official MF outage references entered by provider operators | OPS (operator name in `entered_by`) | provider staff | [LEGAL] | [X] | none |

Outside the database:
- **Application logs**: job ids, kinds, error codes, trace ids, exception types (`JobRunner.cs`, `ErrorHandling.cs`, gateway logs).
  No payloads by design. There is **no test asserting log contents**, and no retention is configured in the repo (platform-dependent).
- **Backups**: contain all of the above for every tenant (see runbooks). Restoring a backup brings back any data deleted after it was
  taken. A deletion re-application procedure is needed (gap R-7).
- **Identity provider**: stores user credentials and MFA factors. It is a sub-processor or separate controller (see DPA draft).
- **Browser**: session cookie `__Host-ios` and antiforgery cookie `__Host-ios-af`. Both are strictly necessary. Cookie-consent analysis
  requires legal review.

## 3. Data-subject and controller requests: what exists vs. gaps

| Request | Exists in code | Gap |
|---|---|---|
| Export / portability for a company (controller = office) | Yes. `POST /api/o/{office}/c/{company}/exports` with `DOCUMENTS_CSV`, `FINDINGS_CSV`, `INVOICE_XML_ZIP`, `OFFBOARDING`. `OFFBOARDING` = documents.csv + findings.csv + original KSeF/manual XML + issued invoice XML and UPO (`DataExportService.WriteZipAsync`). Permission `DocumentsExport`, audited. | Bank data, rules, approvals, customers and the audit log are **not** in the offboarding package. The audit log has a separate CSV export. |
| Export of the audit log | Yes, `GET /api/o/{office}/audit/export?from&to` (office permission `OfficeAuditRead`). | ≤ 366 days per request. |
| Access (Art. 15) for an individual staff member | No dedicated function. Manual SQL by the operator. | R-8 |
| Rectification | Master data (customers, settings) is updatable through the API. Original documents are immutable **by design** (provenance). Corrections are new records. | Legal review of how immutability interacts with rectification. |
| Erasure (Art. 17) / end of contract | Whole-office erasure exists (migration 0030: four-eyes, grace period, blocked by legal hold, deletes blobs, rows and keys); expired exports are erased (0023); retired keys are crypto-shredded after re-encryption (0032). Single documents inside an active office cannot be erased (immutable by design). `offices.retention_until` is unused. | See R-1 to R-4 below; age-based retention of single documents waits for legal periods. |
| Restriction / legal hold | `documents.legal_hold`, `objects.legal_hold` columns exist and are the only mutable fields. | **No API sets them** (grep finds no writer). R-9. |
| Offboarding of an office | Export exists per company. Kill switch exists. | No deletion after the post-termination period. |

## 4. Retention proposals (all configurable, all require review)

| Data | Proposed default | Configurable at | Status |
|---|---|---|---|
| Tax/accounting records (documents, objects, invoices, UPO, bank evidence) | `[TAX-REVIEW: statutory period]` + `[buffer]` | per office (`offices.retention_until`, not implemented) | **requires legal/tax review**. Reviewer pointers: ustawa o VAT, ustawa o rachunkowości, Ordynacja podatkowa. Periods and start dates are **not asserted here**. |
| Audit log | ≥ longest retention of the records it covers | platform | requires review |
| Unpacked KSeF exports in the read gateway | 24 h | `Gateway:ExportRetentionHours` | implemented |
| Generated export downloads | 7 days downloadable | `DataExportService.Retention` (constant, not config) | row expiry implemented; object deletion not |
| Finished jobs | 30 days | (none) | not implemented |
| Webhook inbox | 90 days | (none) | not implemented |
| Users without membership | [X months] after last membership ends | (none) | not implemented |
| Backups (PITR window and snapshots) | [e.g. 35 days PITR + monthly snapshots for N months] | platform | requires review, and must be compatible with erasure |
| Application logs | [e.g. 30 days hot, 1 year archive] | platform | requires review |

## 5. Gap register (privacy)

| Id | Gap |
|---|---|
| R-1 | **Partly fixed (migration 0030):** approving an office erasure sets `offboarding_requested_at` and freezes the office. `offices.retention_until` is still unused. |
| R-2 | **Partly fixed (migration 0030):** whole-office erasure (end of contract or customer request): four-eyes operator approval, immediate freeze, execution by the worker after `Platform:TenantErasureGraceDays` (unset = disabled), blocked by any legal hold; deletes every blob and every row of the office in every table with `tenant_id` (including originals, invoices, audit log and keys), the office and members left without any office (`TenantErasureTests`). **Still missing:** age-based retention of individual documents/invoices inside an active office, and erasure of a single person's data (Art. 17) short of erasing the office; identities at the OIDC provider and backup/PITR copies are not touched (they expire by their own retention). |
| R-3 | **Fixed for office erasure (migration 0030):** the office's wrapped data keys are deleted with its rows, so blob copies left in backups cannot be decrypted once database backups containing the keys have expired. Inside an active office (migration 0032): after a key rotation the worker re-encrypts objects onto the new key and, once `Platform:TenantKeyDestructionGraceDays` is set, destroys the retired key (wrapped bytes cleared), so old blob copies in backups become unreadable once backups holding that key expire. |
| R-4 | **Fixed (migration 0023):** the worker deletes the blob of an expired, unheld export and records it in `app.object_erasures`; the immutable `objects` row (hash) stays as evidence (`RetentionTests`). |
| R-5 | **Partly fixed (migration 0023):** finished jobs of re-runnable kinds are purged after `Platform:JobRetentionDays` (default 30, a proposal requiring legal review); financial-write job rows are kept (`RetentionTests`). |
| R-6 | **Fixed (migration 0031):** the unsalted, reversible IBAN hash (`bank_statements.account_iban_sha256`) was never read; the column and all stored values were dropped. |
| R-7 | No procedure to re-apply erasures after a backup restore. |
| R-8 | No subject-access tooling for staff users. |
| R-9 | No API to set or clear `legal_hold`. |
| R-10 | Lawful bases, controller/processor split, international transfers (IdP and hosting regions) and cookie analysis need legal review. |
