# Build status — InvoiceOS Drop One

Last updated: 2026-12-12 (UTC). This file is the authoritative progress log across context windows.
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
| WP6 | React Polish UI (all sections, types generated from the OpenAPI contract) | done; typecheck, lint, 32 Vitest tests |
| WP7 | Compose stack, Keycloak MFA realm, seed, Playwright E2E, benchmarks | Compose + Keycloak verified; Playwright journey green (14/14, axe 0 violations, no CSP violations; includes UI invoice issuance to the DEMO KSeF simulator, bank matching, two-user four-eyes approval of a chart of accounts and rule set, ERP export and confirmation, office key rotation, a support request and a DEMO plan payment); benchmarks measured (`docs/perf/benchmark-report.md`) |
| WP8 | Terraform (no apply), CI, scans/SBOM, docs, acceptance matrix, release checklist | CI runs on GitHub on every push: all 11 jobs green in run 48511274340 (commit 40bedc1, 2026-12-10; audit anchoring) — .NET build/unit/integration, web, CodeQL ×2, Terraform, secret/vuln/IaC scan + SBOM, 5 container image builds with Trivy gate (earlier runs failed that gate on glibc CVE-2026-136270, fixed by applying Ubuntu security updates in the runtime stage); `infra/aws` Terraform validated + `terraform test` 11/11 (mocked provider, never applied; objects on S3, no EFS); threat model, privacy/DPA draft, incident response, runbooks, local restore drill, ADRs, cost model, tax-rule register, acceptance matrix (`docs/release/acceptance-matrix.md`), release checklist (`docs/release/release-checklist.md`) |

## Verified results (exact commands)
```
dotnet build InvoiceOS.sln              # 0 errors (analyzers as errors)
cd tests/UnitTests && dotnet run --no-build   # InvoiceOS.UnitTests Total: 157, Errors: 0, Failed: 0, Skipped: 0 (2026-12-10, visualization commit)
```
Covered by these tests:
- FA(3) builder: generated XML for VAT 23%, multi-rate + zw, correction (KOR, by difference with StanPrzed) validates against the official `schemat_FA(3)_v1-0E.xsd` (offline, no network resolution); deterministic hash; official SDK sample validates.
- Reconciliation: all 6 cases of `fixtures/cases.json`; duplicate, ambiguous (missing ≠ zero), coverage-limited claims, declared/derived out-of-scope, composite fallback, cross-supplier number clash, determinism under shuffle, stable issue key vs evidence hash, tenant-scoped issue identity, unlinked correction, denominator.
- Import hardening: XXE/DTD/billion-laughs rejection, size cap, error messages do not echo content, FA(2) unsupported, ZIP bomb/traversal/entry-count, CSV formula neutralization, quoted CSV parsing and limits, ERP neutral manifest (hash/count/rejections/value maps/missing-not-zero), 100k-row streaming, invalid UTF-8.
- Bank: camt.053 booked entries only, unsupported format fails closed, partial/multi/one-to-many/refund/currency/overpayment, amount-only never proposed, token boundaries.
- Rules: validation against chart, balance, unknown fields, same-priority conflict, missing/inconsistent totals abstain, simulation diff + gold precision + deterministic report hash, automation policy defaults to review.
- Gateway core: AES-256-GCM sealing bound to context (wrong binding / bit flip / unknown key refused, rotation keeps old ciphertext readable); gateway options bind exactly the configured environments and fail closed on missing/invalid settings; adapter routing (simulator only for demo companies, MF environments only for real companies, environments not enabled in the deployment refused); conservative KSeF session status mapping (440 duplicate and 500 → UNKNOWN, resolved by hash); export package reader pairs XML to metadata by content hash, reports orphan/duplicate/missing/oversized/ambiguous entries, ignores links and directory components, enforces entry and decompression limits.
- Common: Polish calendar (Easter, Wigilia from 2025), MF offline24 example (2025-07-08 + failure 07-09..07-12 → 2025-07-22), emergency reset/total failure, NIP checksum + synthetic NIP prefix 99, Money currency safety, strict decimals, numbering series, recurring occurrence keys, submission state machine (no blind resend), HWM cursor continuation, backoff, AI output guard (strict JSON, chart-bound, injection, abstain), redaction, AI vs rule baseline, entitlements (read/export never blocked).

Web and end-to-end (2026-12-09, commit after fbd8b63):
```
cd web && npm run typecheck && npm run lint && npx vitest run   # typecheck + lint clean; Vitest 4 files, 33 tests passed (2026-12-10)
docker compose -f infra/local/compose.yaml up -d                 # all 20 migrations applied by the migrator service
cd web && npx playwright test                                    # 7 passed (66 s, after migration 0028, migrator/worker images rebuilt, 2026-12-10): auth+TOTP, onboarding, DEMO sync, ERP import, Guard, audit, CSP; axe violations 0
```
Behind the sandbox's TLS-intercepting proxy, `compose build` cannot restore NuGet packages; images were built with
`docker build --network host --secret id=build_ca,src=<proxy CA bundle> --build-arg HTTPS_PROXY=… -f deploy/Dockerfile --target <t> -t invoiceos/<t>:local .`
(documented in `deploy/Dockerfile`). Found and fixed: the API could start before Keycloak had imported the realm, so the first login
returned 500; Keycloak now has a readiness healthcheck and the API waits for it.

Integration tests (real PostgreSQL 17 via Testcontainers, or an existing server via `INVOICEOS_TEST_PG_ADMIN`):
```
cd tests/IntegrationTests && dotnet run --no-build   # InvoiceOS.IntegrationTests Total: 94, Errors: 0, Failed: 0, Skipped: 0, 57 s (Testcontainers PostgreSQL 17, 2026-12-10, storage-check commit)
# AWS credentials present in the sandbox environment are never used: tests and terraform run with AWS_* variables unset.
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

## Local login removed for now (2026-12-12)
- Scope: the local stack only. `infra/local/compose.yaml` now defaults to `Auth:Mode=Dev` (`INVOICEOS_AUTH_MODE`, default `Dev`), which the
  API already refuses outside Development/Testing. Keycloak sits behind compose profile `oidc` and is not started by default.
- The SPA login page signs in the synthetic identity `dev-local@example.test` automatically when the server reports mode `Dev`. Outside
  Dev the page keeps the identity-provider button.
- Unchanged: the OIDC configuration, cookie/CSRF/session checks, the MFA requirement, and the startup guard that refuses Dev mode outside
  Development/Testing (`src/Api/Security/AuthSetup.cs`). No backend code changed. Dev sessions report `mfa: false`.
- Side effect: Logout returns to `/login`, which signs the local identity in again. Sessions are still revoked server-side.
- The Playwright journey (`web/e2e/journey.spec.ts`) drives the Keycloak login and now stops with a clear error unless the stack runs as
  `INVOICEOS_AUTH_MODE=Oidc COMPOSE_PROFILES=oidc docker compose -f infra/local/compose.yaml up --build`.
- Verified (exact commands, 2026-12-12, `web/`):
  - `npm ci` → exit 0
  - `npm run typecheck` → exit 0 (app and e2e tsconfigs)
  - `npm run lint` (`eslint . --max-warnings 0`) → exit 0
  - `npm test` → 5 files, 35 tests passed (new `src/pages/LoginPage.test.tsx`: Dev sign-in runs once under StrictMode and continues to the
    return URL; OIDC mode keeps the identity-provider link and never calls dev-login)
  - `npm run build` → exit 0
  - `npm run check:api` → exit 0
  - `docker compose -f infra/local/compose.yaml config` → Auth__Mode `Dev`, no keycloak service; with `INVOICEOS_AUTH_MODE=Oidc COMPOSE_PROFILES=oidc` → Auth__Mode `Oidc`, keycloak present (config validation only)
- Not verified: the compose stack at runtime, the Playwright journey, and the .NET build and tests. The Docker daemon was not reachable and
  the .NET SDK is not installed in this workspace.
- Next: a Dev-mode E2E journey (second identity via dev-login) is not written. Production OIDC is still the only mode allowed outside
  Development/Testing.

## Benchmarks (measured, `docs/perf/benchmark-report.md`)
4 vCPU / 16 GB, PostgreSQL 17 on the same host, synthetic data, 0 errors. ERP neutral import 10k rows 3.4 s, 100k rows 14.0 s; FA(3) XML
ZIP 10k documents median 18 s; reconciliation 100k × 100k → 200k findings in 34.4 s (worker peak 1.34 GB); 20 concurrent users on 311k
documents / 200k findings: p95 73 ms overall, worst endpoint p95 109 ms (Today dashboard). Targets (10k < 5 min, p95 < 500 ms) met locally;
not yet measured on RDS/Fargate.

## Recent fixes (2026-12-08/09) — found by testing, not assumed
- Import correctness (17 defects, ERP neutral + bank CSV/camt.053): exact 200-column limit, strict UTF-8 readers (BOM skipped, UTF-16/NUL rejected),
  strict manifest (nulls/duplicates rejected, period required), rows outside declared scope rejected, duplicate check only against accepted ids,
  failed ERP import rolls back to a savepoint (no partial snapshot), `rows_rejected` counts every rejection (details capped at 1000) for all import
  kinds, stored-amount scale/range guard, per-`Stmt` bank statements, all `TxDtls` remittance/end-to-end ids, content-based fallback references
  (migration 0013). Chart/orders/export/confirmation formats: strict parsing, CRLF export, orders never partially imported, PARTIALLY_CONFIRMED
  export state (0014).
- Data Protection keys persisted in PostgreSQL, wrapped with the platform master key (0015): sessions/antiforgery survive restarts and work across
  API instances (tested with two hosts).
- Documents list latency: under RLS the array-containment lookup of open findings could not use its GIN index (non-leakproof operator), so each
  listed document scanned all company findings (p95 2.0 s at only 2k docs / 4k findings, 20 sessions). Replaced by a trigger-maintained uuid
  link table `app.finding_document_links` (0016); smoke p95 now 20 ms. 0016 also re-applies 0014's data correction, which had matched no rows
  because the owner role is subject to FORCE RLS (lesson: data migrations must lift FORCE inside their transaction).
- OIDC over local HTTP: correlation/nonce cookies were SameSite=None without Secure, so Chromium dropped them and browser login failed
  ("Correlation failed"); found by the Playwright journey. Now SameSite=Lax only when cookies are not Secure (Development/Testing).
- Compose images: api 360 MB, worker/migrator 358 MB, gateways 377 MB (foreign native runtimes pruned per TARGETARCH). Keycloak login through the
  API verified: session `{"authenticated":true,"mode":"Oidc","mfa":true}` (password + TOTP, `amr` checked by the API).

- Webhook inbox (threat model F-1): a delivery that failed after the inbox insert used to be acknowledged as DUPLICATE on retry. Now a
  claim with expiry (0018); the processed mark is written in the same transaction as the subscription change; overlapping deliveries get
  409 IN_PROGRESS; a known event id with a different payload is rejected. Inbox rows were readable by every tenant (`USING (true)`);
  0019 limits them to the system context and the event's own tenant, with FORCE RLS (`WebhookInboxTests`).
- KMS master key: `AwsKmsMasterKeyProvider` (encryption context pinned, key id pinned on decrypt); Production refuses a local master key
  or an absence-proof delay under 30 min, in API and worker (`ProductionGuards`). Terraform passes the KMS key ARN; IAM allows only
  Encrypt/Decrypt with the `invoiceos:context` encryption-context key.
- Search and exception queue under RLS (0017): prefix search rewritten with leakproof operators and `text_pattern_ops` indexes; queue
  ordered by a generated severity rank with matching partial indexes. Benchmark p95 dropped from 1.9 s / 4.9 s to 17 ms / 16 ms.
- Reconciliation at 200k documents: documents streamed, findings merged 5 000 per statement; worker client command timeout aligned
  with the worker role's 300 s server limit (was Npgsql's 30 s default); foreign-key checks from `finding_events` /
  `finding_document_links` became quadratic when `app.findings` had no statistics for the company (index on (tenant, company) chosen
  over the primary key): the worker now runs `ANALYZE app.findings` after the first chunk of a large merge (0020, MAINTAIN grant).
  Reproduced in isolation: chunks 1.6 → 10.5 s before, ≈ 0.6 s after.

## Known gaps (truthful dispositions, not done)
- Document visualization (DROP-ONE §2): `GET /api/o/{o}/c/{c}/documents/{id}/visualization` returns only stored normalized fields,
  each with its provenance status (PRESENT / MISSING / INVALID / NOT_APPLICABLE / DERIVED; invalid raw text is never exposed). The
  web page "Wizualizacja / PDF" renders it with print CSS; "Drukuj / zapisz jako PDF" uses the browser's print dialog (no server-side
  PDF library). Since 2026-12-11 seller/buyer addresses (TAdres: KodKraju, AdresL1, AdresL2) and payment terms (Fa/Platnosc:
  Zaplacono/DataZaplaty, ZnacznikZaplatyCzesciowej, TerminPlatnosci Termin or TerminOpis, FormaPlatnosci 1–7 with the XSD labels or
  PlatnoscInna/OpisPlatnosci, RachunekBankowy/NrRB masked like bank statements) are read at view time from the hash-verified original
  (`Fa3Details`, names checked against `schemat_FA(3)_v1-0E.xsd`; unknown form codes and bad dates are INVALID, not guessed; a
  tampered blob fails instead of showing altered data). Also read the same way since 2026-12-11 (second step): annotations
  (Adnotacje P_16/P_17/P_18/P_18A/P_23 shown only for value 1, wording quoted from the XSD documentation where it prescribes words;
  Zwolnienie P_19 with P_19A/B/C basis; P_22; PMarzy with its sub-procedures; values other than 1/2 are INVALID), correction reason and
  TypKorekty (XSD labels), settlement (Rozliczenie: charges, deductions, totals, DoZaplaty/DoRozliczenia), transaction terms
  (contracts, orders, batches, Incoterms, contract rate; transport only counted), DodatkowyOpis and the footer (StopkaFaktury,
  KRS/REGON/BDO). Still labelled as not being the invoice nor the MF visualization; omitted: Podmiot3, transport and new-vehicle
  details, Zalacznik, advance-payment data, per-line extras. No KOD I on received documents. `Fa3DetailsTests` 10 (variants
  XSD-validated), unit 172/172, integration 124/124, E2E 11/11 (axe 0) on a rebuilt api image.
- E2E steps added 2026-12-11: 5b bank (synthetic CSV statement paying a synced DEMO invoice → „Propozycja” → confirmed in the
  transaction dialog; a payment without a reference is not proposed), 6e ERP export (rules applied to the period, proposals approved,
  export downloaded and hash-checked, confirmation built from the exported proposal ids/hashes, imported, proposals and export shown as
  confirmed), 6f plans (largest plan chosen, DEMO payment simulated, subscription active). E2E 14/14 (axe 0), run twice in a row on
  Compose (second run in the same office, plan already current).
  Tests: `DocumentVisualizationTests` (2), `Fa3DetailsTests` (6, including XSD validation of the variants), Vitest `decimalText`,
  E2E step 3 (page with address and payment section, axe, Chromium `page.pdf` produces a PDF). Unit 164/164, integration 124/124,
  E2E 11/11 on a rebuilt api image.
- Emergency Data Protection key revocation (OPS-2): `dotnet InvoiceOS.Api.dll --revoke-dataprotection-keys "<reason>"` revokes all
  keys (appended, reason recorded) and creates a new one; old cookies are refused by restarted instances
  (`ApiHostingTests.Revoking_all_data_protection_keys_invalidates_existing_cookies_and_new_logins_work`; run on the Compose stack).
- Post-restore storage check (OPS-1, migration 0028): `dotnet InvoiceOS.Worker.dll --check-storage [--sample N] [--tenant id]` finds
  missing blobs, decrypts a random sample and verifies hash and size, reports orphan blobs and temporary uploads; read-only, exit 1 on
  missing/corrupted objects (`StorageConsistencyCheckTests`; Compose stack: 106 objects, 20 sampled, exit 0).
- Dependency security pin (2026-12-10): CI's `dotnet list package --vulnerable` gate failed on transitive `Microsoft.Bcl.Cryptography`
  10.0.2 (HIGH, GHSA-jhxf-6qff-p2jg; nuget.org flags every 10.0.x up to 10.0.15). `Directory.Packages.props` now enables
  `CentralPackageTransitivePinningEnabled` (the previous property name had no effect) and pins 10.0.16; transitive
  `Microsoft.IdentityModel.*` align from 8.19.2 to the pinned 8.23.0. Advisories will keep appearing: the CI gate is the control.
- Monthly document allowance (enforced, policy needs product approval): `DocumentAllowance` sets the hard cap at included documents
  plus a tolerance (`Platform:DocumentOverageTolerancePercent`, default 20 %, 0–100). KSeF synchronisation is never blocked; manual
  XML and ERP bulk imports that would cross the cap are refused as a whole (`PLAN_DOCUMENT_LIMIT`, re-checked inside the import
  transaction under the plan-limit lock, rolled back to a savepoint so no snapshot or document stays visible); at the cap new
  uploads get HTTP 402. No automatic overage billing. UI: banner on "Dziś" from 80 %, level and cap on "Plany"
  (`ImportCorrectnessTests.Bulk_import_over_the_monthly_document_cap_is_refused_as_a_whole_and_usage_is_unchanged`, unit test).
  Verified 2026-12-10: unit 158/158, integration 95/95, Vitest 33/33, E2E 7/7 (axe 0) on rebuilt images.
- Audit chain anchoring (G-4 residual, F-8; migration 0029): the worker verifies each tenant's new chain segment hourly and writes
  the head (seq, hash) once to an external sink: S3 Object Lock in COMPLIANCE mode (If-None-Match, SHA-256 checksum; Terraform
  `infra/aws/audit_anchor.tf`: locked, versioned, SSE-KMS bucket, deny-delete bucket policy, worker IAM without delete, alarm on
  EventId 4200) or a local file sink (Compose; not WORM, refused in Production). A chain that does not verify is not anchored.
  `dotnet InvoiceOS.Worker.dll --verify-audit-anchors` compares the anchors with the chain and catches a rewrite that recomputes
  every hash (`AuditAnchorTests` 5, `S3AnchorSinkTests` 2 against LocalStack 4.0, `ProductionGuardsTests`, Terraform test 9/9).
  F-8: `app.audit_verify_current()` verifies the whole tenant chain regardless of company scope; the UI shows the last anchor.
  Anchor retention days are a required Terraform input with no default (legal decision).
  Verified 2026-12-10: unit 158/158, integration 103/103, Terraform test 9/9, E2E 7/7 on rebuilt images; Compose worker anchored
  11 tenants and `--verify-audit-anchors` reported ok (exit 0).
- Office erasure (privacy R-1/R-2/R-3, migration 0030; runbook §9): operators propose and a different operator approves
  (`InvoiceOS.Migrator erasure-*`); approval freezes the office (kill switch, memberships revoked, queued jobs cancelled). The worker
  executes only when `Platform:TenantErasureGraceDays` is set (unset by default = disabled; legal decision) and the period has passed:
  blobs first, then every row of the office in every table with `tenant_id` in one transaction (immutability triggers allow it only
  to the owner role inside that function), the office, and members left without any office. Legal hold blocks it. The anchor
  verifier reports erased offices' anchors as erased. Also fixed: setting `legal_hold` on a document always failed (stored generated
  column `invoice_number_lc` is NULL in a BEFORE trigger). `TenantErasureTests` (2); integration 105/105, unit 158/158, E2E 7/7; CLI checked on Compose (propose, four-eyes refusal, reject, cancel, list).
  Not done: age-based retention of single documents/invoices, single-person erasure, OIDC-provider accounts, backup copies.
- Privacy/ops fixes (migration 0031, 2026-12-10): the never-read, reversible unsalted IBAN hash column
  `bank_statements.account_iban_sha256` was dropped (privacy R-6). Optional backup role `invoiceos_backup` (read-only,
  BYPASSRLS, `pg_read_all_data`, default read-only transactions) created by `bootstrap-roles` when a backup password is set
  (Compose and Terraform secret `db/backup`); `BackupRoleTests` dumps with it; Compose dump contained all 216 document rows.
- Sync retry after partial persistence (fixed 2026-12-10): part 0 records the snapshot id on the export run and a retried job continues
  that snapshot; invoices already stored are skipped before their XML is written again (no duplicate originals). `KsefSyncRetryTests`
  (second part fails once; fails on the previous code); integration 111/111, E2E 8/8.
- Server-side sessions (F-10, fixed): every login opens a row in `app.user_sessions` (migration 0021, ≤ 24 h, RLS-forced, reachable
  only through SECURITY DEFINER functions); each `/api` request checks it, so a copied cookie stops working after logout, after
  `POST /api/auth/logout-all` ("Wyloguj wszędzie" in the UI) and when the account is disabled (`SessionRevocationTests`, 5 tests).
- Audit actor binding (G-4, migration 0022): runtime roles can write audit entries only with the actor from the transaction's
  verified context; the API role only `user`/`webhook`, the worker only `worker`; a named actor must be a member of the tenant
  (`AuditActorBindingTests`, 3 tests).
- Retention maintenance (migration 0023, worker scheduler, hourly): finished jobs of re-runnable kinds purged after 30 days
  (configurable, minimum 7; financial-write job rows kept), blobs of expired unheld exports erased with a tombstone (`RetentionTests`, 3 tests).
- Job backlog metric and worker liveness (migration 0024): JSON `JobBacklog` log line every scheduler tick, CloudWatch metric filters and
  alarms (backlog age > 900 s or silent worker; dead jobs); worker `--healthcheck` on a loop heartbeat, wired in Compose and ECS
  (`WorkerHealthTests`, 2 tests; Terraform test `worker_liveness_and_job_backlog_are_monitored`; Compose worker reported healthy).
  Gateways: `--healthcheck` probes their own `/health/live` over loopback (`GatewayHealthProbeTests`, 9 tests; Compose: both healthy).
- KSeF outage declarations (OPS-5, migration 0025): four-eyes operator commands `InvoiceOS.Migrator outage-propose|approve|reject|close|list`;
  runtime roles see ACTIVE declarations only; reference must be an https gov.pl URL (`OutageDeclarationTests`, 3 tests; CLI checked on Compose).
- UPO fetch-later (migration 0026): an invoice accepted without a downloadable UPO gets a `ksef.fetch_upo` job that only attaches the
  UPO (never changes status or KSeF number, never resends); DEMO fault `[DEMO-FAULT:UPO_LATE]`
  (`GatewayFlowTests.Upo_not_yet_available_at_acceptance_is_fetched_later_without_touching_the_invoice`).
- Key rotation (migration 0027, OPS-3/OPS-4): retired master keys (`Platform:RetiredKmsKeyIds`, `Platform:RetiredLocalMasterKeys`)
  stay decrypt-only through `MasterKeyRing`; the worker re-wraps tenant data keys onto the current master key hourly
  (compare-and-swap, worker role only); `POST /api/o/{id}/security/data-key/rotate` (UI button on the security page) makes the
  current tenant key decrypt-only and adds a new active key, audited. Old objects stay readable (`KeyRotationTests`, `MasterKeyRingTests`).
  Not done: re-wrap of Data Protection keys (they unwrap via the ring; runbook §5.2).
- Key retirement (migration 0032): the worker re-encrypts objects still under a retired tenant key hourly (decrypt + hash check, new
  write-once blob, second decrypt check, compare-and-swap of `storage_key`/`key_id` only, old blob deleted; readers racing the swap
  follow the object) and, only when `Platform:TenantKeyDestructionGraceDays` is set, destroys retired keys no live object references
  (`DESTROYED`, wrapped bytes cleared, audited). `KeyRetirementTests` (4); integration 110/110, E2E 8/8 (new step: owner rotates the office key in the UI, an original still
  downloads), 2026-12-10. Compose: after the E2E rotation the worker re-encrypted 11 objects (failed 0, pending 0); `--check-storage
  --sample 200` then decrypted all 172 objects, 0 missing, 0 orphan blobs, exit 0.
- E2E billing step (2026-12-10): seller address in company settings, DEMO write connection, numbering series, customer, draft with
  one line, FA(3)/XSD validation (server amounts 300,00 / 69,00 / 369,00), approval of the exact version, send, worker-driven
  acceptance by the DEMO simulator, attempt row "Przyjęta", UPO link, XML `P_15` = 369.00. Found while writing it: a failed
  validation (e.g. SELLER_ADDRESS_MISSING) was only a transient toast on the invoice page; it now stays as an error box.
- E2E four-eyes step (2026-12-10): the owner uploads a synthetic chart of accounts and submits it; the approval dialog refuses
  the author ("To Twój wniosek", Zatwierdź disabled); the owner invites `weryfikator@example.test` as Reviewer with only
  "Odczyt dokumentów" + "Zatwierdzanie reguł" in this company; the reviewer signs in (password + TOTP) in a separate browser
  context, accepts the invitation link and approves the chart; the owner drafts a rule set over the approved accounts
  (402/221 Dr, 202 Cr), runs the historical simulation and submits; the reviewer approves it and it shows "Tryb cienia".
- Activation telemetry (DROP-ONE §7, migrations 0033/0034, 2026-12-10): until now only `office_created` and
  `subscription_activated` were counted and nothing read the counters. Now a trigger on `onboarding_steps` counts the first time each
  office reaches a milestone (company, connection, import, sync, reconciliation, rule set, accepted invoice; new milestones
  `first_sync`/`first_invoice` marked by the sync and submission processors), a subscriptions trigger counts trials, and the worker
  refreshes the `weekly_active_office` gauge hourly. 0034 backfills milestones reached before 0033 without counting them (it lifts
  FORCE RLS on two tables inside its own transaction; a first version silently found no rows because the owner cannot see tenant rows,
  caught by `TelemetryTests` and mutation-checked). Operator report: `InvoiceOS.Migrator telemetry-report [--days N]` (runbook §10).
  `TelemetryTests` 4; integration 117/117; Compose: migrations applied, report printed, backfill inserted 16 milestones with counters
  unchanged. Support cost is measured since 0035 (next entry).
- Support requests (DROP-ONE §7 "support", migration 0035, 2026-12-11): "Pomoc" page (nav `g h`) where a member files a request
  (category, optional company they can access, subject, message; warning against pasting sensitive data) and sees status, the answer
  and whether support has read it. RLS: own requests; office-scope members see all of the office's; the insert policy forbids
  pre-set answers or filing for someone else; the runtime role has no UPDATE and cannot call the operator functions. At most 20 open
  requests per member. Operators use `InvoiceOS.Migrator support-list|support-open|support-answer` (owner connection); opening and
  answering write `operator` entries (with the operator name) into the office's own audit chain, which still verifies. Each request
  increments the aggregate `support_request` counter shown by `telemetry-report`. Rows are erased with the office (added to
  `TenantErasureTests`). `SupportRequestTests` 6; unit 158/158, integration 123/123, web typecheck/lint/Vitest 33/33, E2E 11/11
  (new step 6d, axe 0) on rebuilt migrator/api/worker images; Compose: 0035 applied, operator list/open/answer exercised, audit shows
  `support.request_created` (user), `support.read_by_operator` and `support.answered_and_closed` (operator), report counts 1.
- S3 blob store (G-2, 2026-12-10): `S3BlobStore` selected by `Platform:BlobBucket` (optional prefix, SSE-KMS key); write-once with
  If-None-Match, SHA-256 checksum, missing blob = FileNotFound (so readers racing a re-encryption follow the object), idempotent delete,
  prefix listing for the storage check. `S3BlobStoreTests` (2, LocalStack): contract, plus encrypted round trip, key retirement and
  `--check-storage` on S3; integration 113/113.
- AWS reference on S3 (2026-12-10): EFS removed from `infra/aws`; private objects bucket (SSE-KMS `data` CMK + bucket key, versioned,
  noncurrent versions expire after `object_store_noncurrent_version_days`=35, TLS-only, PutObject only with SSE-KMS under that key,
  public access blocked); api Get/Put + prefix List (so a missing key is 404, not 403), worker also DeleteObject, both on `objects/`.
  Terraform test 11/11 (2 new runs); cost estimate ≈ 784 USD/month (S3 prices from the official price list, 2026-12-10).
- Open security/operations items from the threat model and runbooks: no external
  `ObjectCipher` needs crypto review (F-6), no age-based retention of single documents/invoices (office erasure exists, migration 0030, disabled until the legal period is set). `pg_dump` uses the optional read-only `invoiceos_backup` role (BYPASSRLS; RDS support for granting BYPASSRLS not verified).
- Reconciliation holds both sides of a company-period in memory, now as slim header-only documents (`ReconProjection`, 2026-12-11; equivalence proven by `ReconProjectionTests`, mutation-checked): peak worker RSS at 100k vs 100k documents fell from 1 342 MB to 974 MB measured back to back (34.0 s vs 38.0 s, 200 000 findings each). Findings and the merge are still in memory; no streaming reconciliation; worker task sized 4 GB. Unit 168/168, integration 124/124.
- E2E journey covers auth (password + TOTP), onboarding, DEMO KSeF connection + sync, document visualization/PDF, ERP import,
  reconciliation + review + month-end, bank statement matching (CSV import, proposal, human confirmation), audit, billing to the DEMO
  simulator, four-eyes chart/rule-set approval (rule set in active mode), ERP export (approval, neutral buffer file download checked
  against its SHA-256, confirmation file import, status „zaksięgowanie potwierdzone”), key rotation, a support request and a DEMO
  plan payment; AI suggestions are covered by API integration tests only.

## Unavailable integrations / external blockers
- KSeF credentials (token or certificate with an NIP context) for MF TEST/PROD: not available. The SDK adapter (`src/KsefGatewayCore/SdkKsefAdapter.cs`)
  is implemented on the official client but has **not been executed against any MF environment**. Gateways allow only `DEMO`/`TEST` by default;
  `PROD` must be listed explicitly and production sends additionally need `ReleaseAllowsProductionSends` (default false) and a per-company grant.
- Two different "DEMO"s: **InvoiceOS DEMO** is the local synthetic simulator (`sim` schema, demo companies only, every artefact labelled `[DEMO]`/`DEMO-`).
  **MF DEMO** (`api-demo.ksef.mf.gov.pl`, `KsefEnvironmentsUris.DEMO` in the SDK) is a separate MF-operated environment; it is not wired in
  this release (its terms of use were not reviewed here): connections accept DEMO (= InvoiceOS simulator), TEST and PROD only.
- To verify on MF TEST once credentials exist (assumptions recorded, not verified): export part hash is SHA-256 (base64) of the encrypted part
  bytes; export status 420 ("from" after HWM) handled as an empty ready package; UPO retrievable by KSeF number right after acceptance (if not,
  the invoice is Accepted and job `ksef.fetch_upo` retries the download with back-off 1 min → 6 h, 12 rounds, then audit `invoice.upo_missing`; acceptance found only by hash lookup has no session reference, so no UPO is fetched — recorded, needs a person); session status codes per SDK constants.
- Simulator simplification: duplicate rule = same seller NIP + invoice number already accepted (MF's exact duplicate rule is not reproduced).
- Payment provider: no sandbox credentials authorised; only the DEMO provider with synthetic signed webhooks exists; live provider fails closed.
- ERP vendor formats (Optima, Symfonia, enova, Rewizor…): no licensed specs; only the neutral `invoiceos.erp-neutral/1` manifest format is supported, vendor formats fail closed.
- Tax treatments / rule templates: require qualified accountant approval before use with real data.

## Policy values (documented, configurable)
- Absence proof delay before an unknown outcome may be declared ProvedAbsent: 60 minutes (`Platform:AbsenceProofMinutes`).
- HMAC tolerance for gateway requests: ±60 s; replays inside the window are absorbed by the per-attempt send ledger.
- Gateway export payload retention: 24 h (sealed at rest, purged by the read gateway).

## Next work
Open items in the Known gaps list (age-based document retention, operator UI — support operators use the CLI);
legal grace period for office erasure; legal retention for audit anchors;
product approval of the document-allowance tolerance; everything in `docs/release/release-checklist.md` that needs external parties.
