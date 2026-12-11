# Acceptance matrix: InvoiceOS Drop One

Source of requirements: `docs/DROP-ONE.md` and `docs/ACCEPTANCE.md`. Every requirement has one disposition:

- **Verified** — implemented and exercised by the named automated test(s) or measurement in this repository.
- **Implemented, not verified externally** — code path exists and passes local tests, but the requirement also needs an
  external system or reviewer that was not available (listed).
- **Gap** — not implemented, or implemented only partially. Stated plainly.
- **External blocker** — needs credentials, licences, legal review or hosted services that the development environment
  does not have and must not fake.

Test commands (all from the repository root, .NET 10 SDK, Docker for PostgreSQL 17):

```
dotnet build InvoiceOS.sln
(cd tests/UnitTests && dotnet run --no-build)          # xunit v3; filter with -class <FQN>
(cd tests/IntegrationTests && dotnet run --no-build)   # real PostgreSQL via Testcontainers or INVOICEOS_TEST_PG_ADMIN
(cd web && npm ci && npm run typecheck && npm run lint && npm test && npm run build)
(cd web && npm run e2e)                                 # Playwright against docker compose (localhost:8080)
(cd infra/aws && terraform init -backend=false && terraform validate && terraform test)
dotnet run -c Release --project tools/Bench -- ...      # see docs/perf/benchmark-report.md
```

Exact latest results are recorded in `BUILD_STATUS.md`; this matrix names the evidence, not the counts.

## 1. ACCEPTANCE.md verification areas

| Area | Requirement | Disposition | Evidence |
|---|---|---|---|
| Build | Clean restore with lockfiles, .NET build/test | Verified locally | `packages.lock.json` per project, `Directory.Packages.props`; CI job `dotnet` (green on GitHub, run 48456350835, 2026-12-10) |
| Build | TS lint/typecheck/test/build | Verified locally | `web/` scripts; CI job `web` |
| Build | No fabricated green results | Verified (process) | `BUILD_STATUS.md` records only observed runs; invalid benchmark runs are marked INVALID by the harness (exit code 2) |
| Local app | Reproducible Compose startup, migrations, synthetic seed | Verified | `infra/local/compose.yaml`; migrator service; seed of DEMO office/companies; Keycloak login with TOTP verified |
| Local app | End-to-end UI journey | Verified | `web/e2e/journey.spec.ts`: 7/7 against Compose (auth + TOTP, onboarding, DEMO sync, ERP import, Guard review, month-end, audit verify, CSP) |
| Local app | Production fails closed with demo adapter/auth | Verified | `ProductionGuardsTests` (no local master key, absence delay ≥ 30 min); `ApiHostingTests`; gateway options tests (`GatewayCoreTests`); production sends refused for demo company (`ApiBillingTests.Production_sends_cannot_be_enabled_for_demo_company`) |
| Auth | MFA via provider | Verified locally | Keycloak realm with TOTP; API checks `amr` (`AuthSetup.cs`); managed production IdP not chosen (release checklist B5) |
| Auth | Session/CSRF | Verified | `ApiWorkflowTests.Unauthenticated_requests_are_rejected_and_csrf_is_enforced`; `ApiOperationsTests.Session_and_antiforgery_survive_across_api_instances_with_encrypted_key_ring` |
| Auth | Server-side session revocation on logout | Verified | `SessionRevocationTests` (copied cookie after logout, logout-all, disabled account, second API instance, no direct table access) |
| Auth | Authorization, revoked memberships | Verified | `TenantIsolationTests.Grants_respect_role_ceiling_and_membership_revocation_cascades_immediately`, `Sql_role_ceiling_matches_domain_role_ceiling` |
| Auth | Cross-tenant access: API | Verified | `ApiWorkflowTests.Cross_tenant_access_through_the_api_is_not_found` |
| Auth | Cross-tenant access: DB | Verified | `TenantIsolationTests` (read/write, ungranted company, no context, pooled-connection leakage, FORCE RLS on all tenant tables); `WebhookInboxTests` (inbox rows invisible to other offices) |
| Auth | Cross-tenant access: jobs | Verified | `JobsTests.Worker_context_for_one_tenant_cannot_assert_another_tenants_job`, `Kill_switch_requester_revocation_and_connection_epoch_stop_jobs` |
| Auth | Cross-tenant access: storage | Verified | `StorageTests` (tenant/company/object-bound encryption, cross-tenant not found, swap detection) |
| Auth | Cross-tenant access: exports | Verified (shared company-scope check) | export routes sit under `/api/o/{office}/c/{company}` and are covered by the same scope filter as the API isolation test; export blobs use the storage tests' scoped encryption |
| Auth | Cross-tenant access: cache | Verified by absence | no server-side cache of tenant data exists (no `IMemoryCache`/distributed/output cache in `src`) |
| XML/CSV | Schema version, malformed inputs, XXE, ZIP bomb, huge streaming, formula injection | Verified | `ImportHardeningTests` (XXE/DTD/billion laughs, size caps, FA(2) unsupported, ZIP bomb/traversal/entry count, CSV formula neutralization, 100k-row streaming, invalid UTF-8) |
| XML/CSV | Missing vs zero, decimal/rounding | Verified | `ErpImportCorrectnessTests`; `ImportCorrectnessTests.Manual_xml_amount_with_more_than_two_decimals_is_rejected_not_rounded`; `Money` tests in `CommonTests` |
| XML/CSV | Corrections | Verified | `Fa3BuilderTests` (KOR by difference), `ReconciliationTests` (unlinked correction) |
| Sync | HWM/export truncation/replay | Implemented, not verified externally | `CommonTests` HWM continuation; `GatewayCoreTests` export package reader; DEMO sync in `GatewayFlowTests`; MF TEST behaviour unverified (no credentials) |
| Sync | Partial package, crash before checkpoint | Implemented, partially verified | package reader reports orphan/missing/duplicate entries (`GatewayCoreTests`); a retry after partial persistence continues the same snapshot and does not store already persisted originals again (`KsefSyncRetryTests`) |
| Sync | Expired/revoked credentials | Verified | `TenantIsolationTests.Gateway_roles_have_no_table_access_and_secrets_need_live_connection_epoch`; gateway refuses stale epoch (`GatewayFlowTests`) |
| Sync | 429/5xx and fairness | Verified (fairness, retry); MF limits external | `JobsTests.Claim_is_fair_across_companies_and_honours_per_company_kind_limits`, `Failure_retries_with_backoff_then_dead_letters`; backoff in `CommonTests` |
| Guard | Identical, mismatch, duplicate, ambiguous, incomplete coverage, outside KSeF | Verified | `ReconciliationTests` (6 fixture cases, duplicate, ambiguous, coverage-limited claims, out-of-scope) |
| Guard | Exact repeatability | Verified | `ReconciliationTests` determinism under shuffle, stable issue key; result hash per run |
| Guard | No silent edits | Verified | findings reopen on changed evidence with an event; originals immutable (`TenantIsolationTests.Original_documents_audit_and_versions_are_immutable_for_runtime_roles`) |
| Bank | Partial/multiple matches, refunds, currency, ambiguity | Verified | `BankTests`, `BankStatementCorrectnessTests` |
| Bank | No payment initiation | Verified by design | no payment-initiation port or endpoint exists; bank matches need human confirmation (`ApiOperationsTests.Bank_import_proposes_reference_matches_and_requires_human_confirmation`) |
| Rules | Tenant scope, version/approval, conflict, simulation | Verified | `RuleEngineTests`; `ApiAutomateTests.Two_person_rules_postings_erp_export_and_confirmation` |
| Rules | No guessed accounts/tax | Verified | rules validated against the approved chart; missing totals abstain (`RuleEngineTests`) |
| Rules | Regression diff and rollback | Verified | simulation diff + deterministic report hash (`RuleEngineTests`); rule versions with effective dates |
| ERP | Valid import/export manifest | Verified | `ErpImportCorrectnessTests`, `ApiFormatIntegrityTests`; format spec `docs/formats/` |
| ERP | Unsupported connector fails honestly | Verified | vendor formats fail closed; only `invoiceos.erp-neutral/1` |
| ERP | External posting confirmation required, no direct DB writes | Verified | `ApiAutomateTests` (export → confirmation import, PARTIALLY_CONFIRMED state); no ERP database adapter exists |
| Billing | Unique numbering, recurring idempotency | Verified | `CommonTests` (numbering series, recurring occurrence keys); `ApiBillingTests` |
| Billing | Schema/totals | Verified | `Fa3BuilderTests` (official FA(3) XSD, multi-rate, zw) |
| Billing | Stale approval | Verified | hash-bound approval (`ApiBillingTests`); gateway re-checks hash (`GatewayFlowTests`, XML_HASH_MISMATCH) |
| Billing | Partial batch | Implemented, not verified externally | per-document outcomes in DEMO; MF batch session unverified |
| Billing | Unknown timeout, no blind resubmit | Verified (DEMO) | `GatewayFlowTests` (response lost → FOUND_BY_HASH; request lost → ProvedAbsent after delay; duplicate delivery → one transmission) |
| Billing | UPO | Implemented (DEMO), external blocker (MF) | DEMO confirmation visibly labelled; UPO fetched later with back-off when not available at acceptance (`GatewayFlowTests.Upo_not_yet_available_at_acceptance_is_fetched_later_without_touching_the_invoice`) |
| Billing | Correction | Verified | `Fa3BuilderTests` KOR |
| Billing | Verified offline deadlines | Verified against MF example | `CommonTests` (offline24 example 2025-07-08, Polish calendar); re-verification before release (checklist C3) |
| AI | No-model mode | Verified | `ApiOperationsTests.Ai_is_off_by_default_and_demo_model_only_suggests` |
| AI | Valid/invalid suggestions, injection, abstention | Verified | `CommonTests` AI output guard (strict JSON, chart-bound, injection, abstain) |
| AI | No write privileges, source preservation, no cross-tenant learning | Verified by design + test | suggestions only; DEMO model is deterministic and stateless; no training path exists |
| AI | Real local/private model | External blocker | no model approved; DEMO model labelled |
| Subscription | Signed webhook, duplicate event | Verified (DEMO provider) | `ApiOperationsTests.Demo_checkout_activates_subscription_and_forged_webhooks_are_rejected`; `WebhookInboxTests` (retry after failure, in-progress overlap, payload swap) |
| Subscription | Provider sandbox | External blocker | payment sandbox not authorized |
| Subscription | Entitlement checks | Verified | entitlement tests in `CommonTests`; `ApiOperationsTests.Invitations_respect_the_plan_user_limit_counting_open_invitations` |
| Subscription | Monthly document volume allowance | Implemented (policy pending product approval) | hard cap = included + 20 % tolerance; bulk XML/ERP imports refused all-or-nothing (`PLAN_DOCUMENT_LIMIT`, 402 at cap); KSeF sync never blocked; `ImportCorrectnessTests` |
| Subscription | No card storage | Verified by design | hosted checkout; inbox stores only ids and payload hash |
| Operations | No secrets/payload in logs | Verified (partial) | redaction tests in `CommonTests`; worker logs only codes; full log audit is part of the pentest |
| Operations | Restore/rollback drill | Verified locally | `docs/operations/drills/2026-12-restore-drill.md`; post-restore `--check-storage` (OPS-1, `StorageConsistencyCheckTests`); platform PITR not drilled |
| Operations | Health and alerting | Implemented, partially | health endpoints; CloudWatch alarms in `infra/aws/monitoring.tf` incl. job backlog age, silent worker and dead jobs; worker heartbeat health check (`WorkerHealthTests`, Terraform test); gateway `--healthcheck` probe (`GatewayHealthProbeTests`) |
| Operations | Measured latency/throughput/cost | Verified locally | `docs/perf/benchmark-report.md`, `docs/perf/cost-model.md` |
| Operations | Vulnerability scans | Implemented | CI jobs `security`, `images`, `codeql`, npm audit, vulnerable NuGet |
| UX | Keyboard navigation, accessibility | Verified (automated scope) | axe checks on every journey page: 0 violations; component tests; manual screen-reader/keyboard audit not done |
| UX | Polish labels | Verified | `labels.test.ts`, `format.test.ts` |
| UX | Real data-backed screens, status/error/coverage visibility | Verified | UI uses the generated OpenAPI client only; coverage shown per run |
| UX | Full demo journey | Verified (core journey) | browser journey above; billing/automation/plans via API integration tests only |

## 2. DROP-ONE.md journeys

| # | Journey | Disposition | Notes |
|---|---|---|---|
| 1 | Onboarding, invites, roles, memberships, company setup, connections, settings, trial, plan usage, DEMO labelling | Verified | API + UI; invitation limit per plan; DEMO office/companies labelled; real KSeF connection needs credentials |
| 2 | KSeF sync with official SDK, separate read/write grants, XSD, hardened parsing, HWM, rate limits, coverage, revoke/expiry, original XML + hash | Implemented, not verified externally | DEMO end to end; SDK adapter never executed against MF (external blocker) |
| 2 | Document list/search/detail, export | Verified | p95 within target at 300k documents (benchmark) |
| 2 | PDF visualization | Implemented (partial) | Printable visualization from normalized fields with provenance; PDF via the browser print dialog; parser-read fields plus addresses, payment terms, annotations, correction data, settlement, transaction terms, additional descriptions and footer read from the hash-verified original (accounts masked); omits Podmiot3, transport/vehicle details, attachment, advance data; labelled as not the invoice (`DocumentVisualizationTests`, `Fa3DetailsTests`, E2E step 3) |
| 2 | Manual XML upload, neutral ERP import with manifest and coverage, bank import (camt.053, CSV) | Verified | |
| 3 | Guard: deterministic checks, corrections, coverage-aware, bank–ERP–KSeF matching, exception inbox, evidence, assignment, comments, bulk review, reopen, audit, month-end report/export | Verified | |
| 4 | Automate: chart, typed rules, replay, shadow, regression, versions, conflicts, rollback, approvals, ERP buffer export + confirmation, policy-bound automation | Verified | vendor ERP connectors: external blocker |
| 5 | Billing: customers/catalog, numbering, recurring, CSV/ERP orders, drafts, FA(3), totals/rounding, approval hash, write gateway | Verified | |
| 5 | Interactive/batch sessions, encryption via SDK, UPO, offline/outage modes | Implemented, not verified externally | DEMO only; UPO fetch-later implemented; outage declarations via four-eyes operator commands (`OutageDeclarationTests`, migration 0025) |
| 5 | Production sends default off | Verified | |
| 6 | Intelligence: deterministic-first, optional model, suggestions only, default off | Verified (DEMO model) | real model: external blocker |
| 7 | Commercial: Polish UI, onboarding checklist, plans 299/599/1199 PLN as hypotheses, subscription/trial, hosted payment adapter, settings, export/offboarding, trust center, telemetry | Implemented (telemetry: activation funnel, trial/conversion and weekly-active gauge counted, operator report `telemetry-report`, `TelemetryTests`; support requests on the Pomoc page with audited operator read/answer CLI and a `support_request` counter, `SupportRequestTests` 6 + E2E 6d) | provider sandbox not authorized; offboarding/erasure jobs are gaps (G-2, OPS-6) |

## 3. Architecture, data, security, performance clauses

| Clause | Disposition | Evidence |
|---|---|---|
| Modular monolith + worker + separate read/write KSeF gateways, own DB roles | Verified | ADR 0001; `GatewayFlowTests` |
| Outbox, fenced leases, idempotency, fair scheduling | Verified | `JobsTests`, ADR 0004 |
| Non-owner FORCE RLS, no BYPASSRLS runtime | Verified | `TenantIsolationTests` |
| Envelope encryption, KMS reference | Verified (code) | `StorageTests`, `AwsKmsMasterKeyProviderTests` (fake KMS client; real KMS not called) |
| Key rotation/revocation | Implemented (partial) | Data Protection and gateway keys rotate; master-key switch with decrypt-only retired keys and hourly re-wrap, tenant data-key rotation via API/UI (migration 0027, `KeyRotationTests`, `MasterKeyRingTests`). emergency Data Protection key revocation via the API image command (`ApiHostingTests`); hourly verified object re-encryption onto the active key and grace-gated key destruction (migration 0032, `KeyRetirementTests`; destruction disabled until the grace period is decided) |
| Object storage deletion (retention/erasure) | Implemented for whole offices (disabled until legal period set); per-document retention missing | four-eyes office erasure deletes blobs, all rows and keys, legal hold blocks it (`TenantErasureTests`, migration 0030); expired exports erased (`RetentionTests`); no age-based retention of single documents; S3 blob store (`S3BlobStoreTests`, LocalStack) deployed by the AWS reference, not run against AWS |
| Audit tamper detection | Verified (AWS anchor bucket not applied) | hash chain verified; actor fields bound (`AuditActorBindingTests`, 0022); chain heads anchored to S3 Object Lock and compared by `--verify-audit-anchors`, catching a fully recomputed rewrite (`AuditAnchorTests`, `S3AnchorSinkTests` on LocalStack, migration 0029); last ≤ 1 h not yet anchored |
| IaC with no apply | Verified offline | `infra/aws`, `terraform test` (mocked provider) |
| CI with tests, scans, SBOM | Implemented | `.github/workflows/ci.yml` runs on GitHub on every push; all 11 jobs green in run 48456350835 (2026-12-10) |
| Threat model, DPA, retention, incident, runbooks, restore drill, dashboards/alerts, cost model | Delivered as drafts | `docs/security`, `docs/privacy`, `docs/operations`, `docs/perf` |
| Benchmarks 1k/10k/100k, p50/p95, throughput, memory, cost | Verified locally | `docs/perf/benchmark-report.md` |
| Customer-managed deployment via same artifacts | Implemented (template) | same images + Terraform root module; not exercised |

## 4. Release conditions (ACCEPTANCE.md) — all open

KSeF TEST results, vendor ERP verification, independent security review/pentest, accounting/tax/legal/RODO review, verified
platform backup restore, risk acceptance, release approvals and customer grants. Tracked in `docs/release/release-checklist.md`.
