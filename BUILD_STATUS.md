# Build status — InvoiceOS Drop One

Last updated: 2026-12-08 (UTC). This file is the authoritative progress log across context windows.
Rule: only results actually observed are recorded here. "Not verified" means not verified.

## Toolchain (verified in this workspace)
- .NET SDK 10.0.404 (LTS line, `global.json` pins 10.0.x with rollForward latestFeature), installed at `/root/.dotnet`.
- Docker 27 (daemon started manually in the sandbox), images `postgres:17-alpine`, `quay.io/keycloak/keycloak:26.4`.
- Official MF KSeF C# client `CIRFMF/ksef-client-csharp` v2.11.0, git submodule `vendor/ksef-client-csharp` @ `d4d9dc43a0521e4af3f73f02215937b8159fd538`, compiled from source for net10.0 via `vendor/build/*` wrapper projects (the upstream NuGet feed is GitHub Packages and needs a PAT; building from pinned source avoids that blocker).
- Official FA(3) / UPO XSDs copied from `CIRFMF/ksef-docs` / SDK into `vendor/ksef-api-schemas/` (provenance in that folder's README/LICENSE).

## Work packages
| WP | Scope | State |
|----|-------|-------|
| WP1 | Solution skeleton, pinned deps, SDK build | done |
| WP2 | Domain core + unit tests | done for current domain surface |
| WP3 | SQL schema, roles, FORCE RLS, outbox/jobs/fencing, audit chain, encrypted storage | done |
| WP4 | API/BFF (OIDC cookie + CSRF, Dev auth for local/tests only), authz, endpoints for all modules, OpenAPI contract + drift test | done |
| WP5 | Worker host, KSeF read/write gateways (official SDK adapter + InvoiceOS DEMO simulator), send ledger, reconciliation | done except live MF verification (external blocker below) |
| WP6 | React Polish UI | pending |
| WP7 | Compose stack, Keycloak MFA realm, seed, Playwright E2E, benchmarks | pending |
| WP8 | Terraform (no apply), CI, scans/SBOM, docs, acceptance matrix, release checklist | pending |

## Verified results (exact commands)
```
dotnet build InvoiceOS.sln              # 0 errors (analyzers as errors)
cd tests/UnitTests && dotnet run --no-build   # InvoiceOS.UnitTests Total: 110, Errors: 0, Failed: 0, Skipped: 0
```
Covered by these tests:
- FA(3) builder: generated XML for VAT 23%, multi-rate + zw, correction (KOR, by difference with StanPrzed) validates against the official `schemat_FA(3)_v1-0E.xsd` (offline, no network resolution); deterministic hash; official SDK sample validates.
- Reconciliation: all 6 cases of `fixtures/cases.json`; duplicate, ambiguous (missing ≠ zero), coverage-limited claims, declared/derived out-of-scope, composite fallback, cross-supplier number clash, determinism under shuffle, stable issue key vs evidence hash, tenant-scoped issue identity, unlinked correction, denominator.
- Import hardening: XXE/DTD/billion-laughs rejection, size cap, error messages do not echo content, FA(2) unsupported, ZIP bomb/traversal/entry-count, CSV formula neutralization, quoted CSV parsing and limits, ERP neutral manifest (hash/count/rejections/value maps/missing-not-zero), 100k-row streaming, invalid UTF-8.
- Bank: camt.053 booked entries only, unsupported format fails closed, partial/multi/one-to-many/refund/currency/overpayment, amount-only never proposed, token boundaries.
- Rules: validation against chart, balance, unknown fields, same-priority conflict, missing/inconsistent totals abstain, simulation diff + gold precision + deterministic report hash, automation policy defaults to review.
- Gateway core: AES-256-GCM sealing bound to context (wrong binding / bit flip / unknown key refused, rotation keeps old ciphertext readable); gateway options bind exactly the configured environments and fail closed on missing/invalid settings; adapter routing (simulator only for demo companies, MF environments only for real companies, environments not enabled in the deployment refused); conservative KSeF session status mapping (440 duplicate and 500 → UNKNOWN, resolved by hash); export package reader pairs XML to metadata by content hash, reports orphan/duplicate/missing/oversized/ambiguous entries, ignores links and directory components, enforces entry and decompression limits.
- Common: Polish calendar (Easter, Wigilia from 2025), MF offline24 example (2025-07-08 + failure 07-09..07-12 → 2025-07-22), emergency reset/total failure, NIP checksum + synthetic NIP prefix 99, Money currency safety, strict decimals, numbering series, recurring occurrence keys, submission state machine (no blind resend), HWM cursor continuation, backoff, AI output guard (strict JSON, chart-bound, injection, abstain), redaction, AI vs rule baseline, entitlements (read/export never blocked).

Integration tests (real PostgreSQL 17 via Testcontainers, or an existing server via `INVOICEOS_TEST_PG_ADMIN`):
```
cd tests/IntegrationTests && dotnet run --no-build   # InvoiceOS.IntegrationTests Total: 40, Errors: 0, Failed: 0, Skipped: 0 (external PostgreSQL 17 mode, 2026-12-08)
# gateway flow class repeated 3x: 7/7 each run
```
Covered: migrations recorded + checksummed + idempotent re-run; runtime roles not superuser/BYPASSRLS; every app table has RLS and all tenant
tables FORCE it; cross-tenant read/write/spoofed company ids blocked; ungranted company invisible inside the same tenant; no context = no rows;
context does not leak across pooled transactions (single-connection pool); immutable originals/audit for runtime and owner roles; gateway-only
credential access with purpose + revocation epoch checks; SQL role ceiling = domain role ceiling; grant ceiling enforced; membership revocation
cascades to grants and principal context immediately; audit hash chain verifies and detects tampering; outbox atomic with business transaction;
idempotent enqueue; lease expiry + fencing token rejects stale worker; retry/backoff/dead-letter; per-company fairness and per-kind limits;
kill switch, requester revocation and connection epoch stop running jobs; cross-tenant fence mismatch; envelope-encrypted object storage
(chunked AES-GCM bound to tenant/company/object) with roundtrip, no plaintext at rest, cross-tenant not-found, swap and bit-flip detection.

API (real host via WebApplicationFactory, real PostgreSQL): unauthenticated → 401, CSRF and cross-origin state changes refused, unknown API route
is JSON 404; cross-tenant access → not found; import → reconcile → review → month-end → audit verify → export workflow; bank import proposes
reference matches and requires human confirmation; two-person rule approval, postings, ERP buffer export and confirmation; production sends
cannot be enabled for a demo company; AI off by default, DEMO model only suggests; DEMO checkout with signed webhook, forged webhooks rejected;
kill switch blocks writes but not reads; billing draft → validate (number allocation, XSD) → hash-bound approval; without a gateway the send
fails closed with a known outcome (never "Submitted"); committed OpenAPI contract equals the generated one.

KSeF gateways (both real gateway applications in-process over HTTP with HMAC, own DB roles `invoiceos_gw_read`/`invoiceos_gw_write`/`invoiceos_sim`,
DEMO simulator only — no MF environment is contacted):
- DEMO invoice submitted → reconciled → Accepted with `DEMO-{nip}-…` number and a stored confirmation that is visibly DEMO (namespace
  `urn:invoiceos:demo:potwierdzenie:1`, not an MF UPO); registered content hash equals the approved XML hash.
- Duplicate delivery of the same signed submit request (retrying proxy / replay inside the HMAC window): both responses describe one
  transmission, the simulator holds exactly one invoice (send ledger).
- Response lost after registration → SubmittedUnknown → reconciliation finds it by content hash (FOUND_BY_HASH), no resend, one attempt.
- Request lost before registration → SubmittedUnknown → conclusive lookup → ProvedAbsent → invoice back to Approved for a human decision
  (absence-proof delay set to 0 in tests; default policy 60 min).
- Semantic rejection (450) recorded with status and DEMO-labelled description.
- Kill switch set while a submission is queued: nothing reaches the gateway.
- DEMO sync: both subject types persisted, 8 seeded incoming invoices imported as DEMO documents, coverage COMPLETE, cursors advanced.
- Gateway security: health public, internal routes POST-only and HMAC-authenticated (unsigned, wrong secret, stale timestamp, cross-gateway
  secret → 401); a caller holding the secret still cannot send (attempt/fence/hash/approval re-checked in the DB → ATTEMPT_NOT_SUBMITTING,
  XML_HASH_MISMATCH); purpose separation (write connection unusable for export); stale epoch, kill switch, revocation and foreign tenant ids
  refused by the gateway itself.
- KOD I verification links identical to the official `VerificationLinkService` (KSeF.Client 2.11.0) for TEST and PROD over 500 random hashes/dates;
  DEMO never yields an MF link.
- Regression: audit-detail guard no longer rejects SHA-256 hex containing ten consecutive digits (previously made ~1 in 20 invoice validations
  fail with 500); bare NIP/IBAN-like values are still refused.

## Unavailable integrations / external blockers
- KSeF credentials (token or certificate with an NIP context) for MF TEST/PROD: not available. The SDK adapter (`src/KsefGatewayCore/SdkKsefAdapter.cs`)
  is implemented on the official client but has **not been executed against any MF environment**. Gateways allow only `DEMO`/`TEST` by default;
  `PROD` must be listed explicitly and production sends additionally need `ReleaseAllowsProductionSends` (default false) and a per-company grant.
- Two different "DEMO"s: **InvoiceOS DEMO** is the local synthetic simulator (`sim` schema, demo companies only, every artefact labelled `[DEMO]`/`DEMO-`).
  **MF DEMO** (`api-demo.ksef.mf.gov.pl`, `KsefEnvironmentsUris.DEMO` in the SDK) is a separate MF-operated environment; it is not wired in
  this release (its terms of use were not reviewed here): connections accept DEMO (= InvoiceOS simulator), TEST and PROD only.
- To verify on MF TEST once credentials exist (assumptions recorded, not verified): export part hash is SHA-256 (base64) of the encrypted part
  bytes; export status 420 ("from" after HWM) handled as an empty ready package; UPO retrievable by KSeF number right after acceptance (if not,
  the invoice is Accepted with UPO missing — fetch-later job still to be added); session status codes per SDK constants.
- Simulator simplification: duplicate rule = same seller NIP + invoice number already accepted (MF's exact duplicate rule is not reproduced).
- Payment provider: no sandbox credentials authorised; only the DEMO provider with synthetic signed webhooks exists; live provider fails closed.
- ERP vendor formats (Optima, Symfonia, enova, Rewizor…): no licensed specs; only the neutral `invoiceos.erp-neutral/1` manifest format is supported, vendor formats fail closed.
- Tax treatments / rule templates: require qualified accountant approval before use with real data.

## Policy values (documented, configurable)
- Absence proof delay before an unknown outcome may be declared ProvedAbsent: 60 minutes (`Platform:AbsenceProofMinutes`).
- HMAC tolerance for gateway requests: ±60 s; replays inside the window are absorbed by the per-attempt send ledger.
- Gateway export payload retention: 24 h (sealed at rest, purged by the read gateway).

## Known follow-ups
- Fetch UPO later when it is not yet available at acceptance.
- Sync retry after partial persistence creates a new snapshot id (documents deduplicate on the KSeF-number unique index).

## Next work
WP6: React/TypeScript/Vite Polish UI for all sections (Today, Exceptions, Companies, Documents, Reconciliation, Accounting, Billing, Automations,
Integrations, Month-end, Audit, Security, Plans) with types generated from `contracts/openapi.v1.json`. Then WP7 (Compose/Keycloak/E2E/benchmarks)
and WP8 (IaC, CI, scans, docs, acceptance matrix).
