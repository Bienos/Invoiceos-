# UMOWA POWIERZENIA PRZETWARZANIA DANYCH OSOBOWYCH: WZÓR ROBOCZY / DRAFT TEMPLATE

> **DRAFT. FOR LEGAL REVIEW. NOT FOR SIGNATURE.**
> This is a structural template for an Art. 28 GDPR (RODO) data processing agreement, written by the engineering team from what the
> InvoiceOS code actually does (docs/privacy/data-inventory-and-retention.md, docs/security/threat-model.md). It contains **no legal
> conclusions**. Every `[LEGAL: …]` marker needs a decision from qualified counsel. Sub-processors are **placeholders**: the AWS reference
> architecture is not provisioned and no provider contracts exist. The Polish wording is a working draft and has not been reviewed by a
> lawyer. If the two language versions differ, `[LEGAL: decide which version prevails]`.
>
> Reference text: Regulation (EU) 2016/679 (GDPR / RODO), Art. 28, https://eur-lex.europa.eu/eli/reg/2016/679/oj

---

## Strony / Parties

1. **Administrator / Controller:** `[nazwa biura rachunkowego / klienta]`, NIP `[…]`, adres `[…]` ("Administrator").
2. **Podmiot przetwarzający / Processor:** `[podmiot prowadzący InvoiceOS]`, NIP `[…]`, adres `[…]` ("Procesor").

`[LEGAL: confirm the controller/processor split. For the office's client data the office is presumably the controller, or itself a
processor for its clients. In that case this agreement is a sub-processing agreement (dalsze powierzenie). Confirm.]`

## §1 Przedmiot i czas trwania / Subject matter and duration

1. Procesor przetwarza dane osobowe w imieniu Administratora wyłącznie w celu świadczenia usługi InvoiceOS, opisanej w Umowie Głównej
   `[ref]`: synchronizacji z KSeF, importu dokumentów i wyciągów, uzgadniania, automatyzacji księgowań (propozycje) oraz wystawiania faktur.
2. The agreement lasts as long as the Main Agreement, plus the period needed for return or deletion under §9.

## §2 Charakter i cel przetwarzania / Nature and purpose

Operations performed by the software, taken from the code: collection (KSeF sync via the official MF client, file uploads),
storage (PostgreSQL, encrypted object storage), structuring and comparison (reconciliation), consultation (UI, API), export
(CSV/XML/ZIP), transmission to KSeF (only after a human approval bound to the exact XML hash), and pseudonymised aggregate statistics
(`telemetry_daily`, counts only).

Processing excluded by design: payment initiation, sending raw documents to external AI models (no such adapter exists), training models
on client data, and direct writes to ERP databases.

## §3 Rodzaje danych i kategorie osób / Types of data and data subjects

| Kategoria osób / Data subjects | Dane / Data | Source table(s) |
|---|---|---|
| Pracownicy Administratora (users) | imię i nazwisko (display name), e-mail, identyfikator IdP, rola, historia uprawnień, dziennik audytu | `users`, `memberships`, `company_grants`, `audit_log` |
| Kontrahenci klientów, w tym JDG / counterparties incl. sole traders | nazwa/imię i nazwisko, NIP, adres, dane z faktur | `documents`, `objects`, `customers`, `invoices` |
| Płatnicy/odbiorcy przelewów / payers | nazwa, zamaskowany numer rachunku, tytuł przelewu, kwoty | `bank_transactions`, `bank_statements` |
| Osoby kontaktowe klientów | e-mail | `customers.email` |

Special categories (Art. 9) data: not intended. `[LEGAL: invoice line text may incidentally contain such data. Address this.]`

## §4 Obowiązki Procesora / Processor obligations (Art. 28(3))

Clauses (a) to (h) mirror Art. 28(3) GDPR. `[LEGAL: draft the operative wording.]` Engineering notes on what the system supports:

- (a) Documented instructions: the configuration (per-company settings, rules, approvals) is the instruction channel. `[LEGAL]`
- (b) Confidentiality of personnel: `[LEGAL / HR]`.
- (c) Art. 32 measures: see Annex 2.
- (d) Sub-processors: see §6 and Annex 1.
- (e) Assistance with data-subject requests: exports exist (Annex 2). **Erasure tooling does not exist yet**
  (data-inventory gaps R-2, R-3, R-4). `[LEGAL: do not promise timelines the product cannot meet.]`
- (f) Assistance with Art. 32–36: see docs/operations/incident-response.md for breach notification support.
- (g) Return or deletion at the end of the agreement: see §9.
- (h) Audits and information: the audit log can be exported (`/audit/export`). The hash-chain verification is available to the
  Administrator (`/audit/verify`).

## §5 Bezpieczeństwo / Security (Art. 32)
See Annex 2. `[LEGAL: Annex 2 should describe measures. It must not be phrased as a guarantee. No independent security review or
pentest has been performed yet (docs/ACCEPTANCE.md release conditions).]`

## §6 Dalsze powierzenie / Sub-processing

1. Administrator wyraża `[ogólną / szczegółową]` zgodę na podmioty z Załącznika 1. `[LEGAL: general vs specific authorisation]`
2. Change notice period: `[LEGAL: e.g. 30 days]`, with a right to object.

## §7 Naruszenia / Personal data breaches

1. Procesor zawiadamia Administratora bez zbędnej zwłoki, nie później niż w ciągu `[LEGAL: X h]` od stwierdzenia naruszenia.
   Engineering proposal: ≤ 24 h, so the Administrator can meet the 72 h deadline in Art. 33(1) GDPR.
2. Content of the notice follows Art. 33(3). Template: docs/operations/incident-response.md §7.

## §8 Przekazywanie poza EOG / International transfers
Hosting target: AWS EU region `[placeholder, e.g. eu-central-1 / eu-north-1; not provisioned]`. Identity provider region: `[TBD]`.
`[LEGAL: transfer analysis for each sub-processor, including any US-parent access.]`

## §9 Zakończenie / Termination: return and deletion
1. Return: the offboarding export (`OFFBOARDING` ZIP per company: documents.csv, findings.csv, original KSeF/manual XML, issued invoice XML
   and UPO) plus the audit-log CSV export. **Not included today:** bank data, rules, approvals, customer master data
   (data-inventory §3).
2. Deletion: `[LEGAL: deletion period, and the legal-retention exception where tax law requires retention]`.
   **Engineering status: no automated deletion exists** (R-1…R-4). Backups keep data until they age out under the backup retention.

## §10 Postanowienia końcowe / Final provisions
`[LEGAL]`

---

## Załącznik 1: Lista dalszych podmiotów przetwarzających / Annex 1: sub-processors (PLACEHOLDERS)

| # | Placeholder | Purpose | Data | Location | Status |
|---|---|---|---|---|---|
| 1 | Amazon Web Services EMEA SARL `[confirm entity]`: compute (`[ECS/Fargate?]`), managed PostgreSQL (`[RDS?]`), object storage (`[S3?]`), key management (`[KMS?]`), logs (`[CloudWatch?]`), backups | hosting of API, worker, gateways, DB, blobs, keys, logs, backups | all categories in §3 | `[EU region]` | **placeholder**: no IaC in repo, no account provisioned |
| 2 | Managed OIDC identity provider `[TBD; local dev uses self-hosted Keycloak 26.4]` | authentication, MFA | user e-mail, name, MFA factors | `[TBD]` | **placeholder** |
| 3 | Payment provider `[TBD; schema allows 'STRIPE', no adapter exists]` | subscription billing for the office (hosted checkout, no card data in InvoiceOS) | office billing contact, subscription refs | `[TBD]` | **placeholder**. Possibly a separate controller relationship `[LEGAL]` |
| 4 | Private AI model host `[none; AI off by default, no external adapter]` | optional classification | redacted text only | n/a | **not used** |
| n/a | Ministerstwo Finansów, KSeF | statutory e-invoicing system | invoice data | PL | Not a sub-processor. `[LEGAL: characterise MF/KSeF; likely a recipient under law, not a processor]` |

E-mail delivery: **none.** The code does not send e-mail. Invitation links are handed over by the inviting user.

## Załącznik 2: Środki techniczne i organizacyjne / Annex 2: technical and organisational measures (as implemented)

Each line points to the code. Wording is descriptive, not a warranty.

- **Tenant isolation:** PostgreSQL row-level security, enabled and forced on tenant tables. Runtime roles without superuser or BYPASSRLS.
  Transaction-local tenant context (`0007_security.sql`, `Db.cs`). Re-verified after restore in
  docs/operations/drills/2026-12-restore-drill.md.
- **Least privilege per process:** separate DB roles for API, worker, KSeF read gateway and KSeF write gateway (`bootstrap_roles.sql`).
- **Authentication:** managed OIDC with mandatory MFA (`amr` check) and verified e-mail. Secure, HttpOnly, `__Host-` cookies. CSRF
  tokens and origin checks (`AuthSetup.cs`).
- **Encryption at rest (application layer):** per-tenant data keys wrapped by a platform master key. AES-256-GCM per object
  (`Crypto.cs`). KSeF credentials sealed by the gateways and never readable by the API role. **Production KMS integration not yet
  implemented.**
- **Integrity / accountability:** append-only, hash-chained audit log with a verification function. Immutable original documents and
  invoice versions.
- **Financial write safety:** hash-bound approval, two-person approval for production sends, production sends off by default, kill
  switch per office and company.
- **Input hardening:** XML (no DTD/XXE), ZIP (bomb, traversal) and CSV (formula injection) protections (unit tests in `tests/UnitTests/Imports`).
- **Logging:** no document payloads, tokens or NIP/IBAN in audit details (enforced). Error responses do not echo data.
- **Backup/restore:** procedure and drill: docs/operations/runbooks.md, docs/operations/drills/2026-12-restore-drill.md (local drill only).
- **Not yet in place (disclose to the Administrator):** independent pentest, KMS, production infrastructure, automated deletion and
  retention, server-side session revocation.
