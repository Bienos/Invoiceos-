# InvoiceOS threat model (STRIDE): Drop One

Status: **release-evidence draft, 2026-12-09.** This model was derived from the code in this repository at the commit that adds this
file. It is **not** an independent security review or a penetration test. Both are still release conditions (docs/ACCEPTANCE.md).
Every mitigation below names the file that implements it and, where one exists, the test that exercises it. A threat with no test is
marked **untested**. A threat with no code is a **gap**.

Notation: `IT:` = `tests/IntegrationTests/...`, `UT:` = `tests/UnitTests/...`, `Class.Method` = xUnit test.

## 1. Scope and components

| # | Component | Process / identity | Code |
|---|---|---|---|
| C1 | SPA (React/Vite, Polish UI) | browser, same origin as the API | `web/` |
| C2 | API / BFF | `InvoiceOS.Api`, DB role `invoiceos_app` | `src/Api/Program.cs`, `src/Api/Security/*` |
| C3 | Worker | `InvoiceOS.Worker`, DB role `invoiceos_worker` | `src/Worker/*`, `src/Infrastructure/Jobs/*` |
| C4 | KSeF read gateway | `InvoiceOS.KsefReadGateway`, DB role `invoiceos_gw_read` (+ `invoiceos_sim` for DEMO) | `src/KsefReadGateway`, `src/KsefGatewayCore/*` |
| C5 | KSeF write gateway | `InvoiceOS.KsefWriteGateway`, DB role `invoiceos_gw_write` (+ `invoiceos_sim`) | `src/KsefWriteGateway`, `src/KsefGatewayCore/*` |
| C6 | PostgreSQL 17 | roles `invoiceos_owner` (DDL only), runtime roles above | `src/Infrastructure/Database/Migrations/*.sql`, `bootstrap_roles.sql` |
| C7 | Object storage (encrypted blobs) | via API/Worker | `src/Infrastructure/Storage/ObjectStorage.cs`, `Crypto.cs` |
| C8 | Platform master key | `IMasterKeyProvider` | `src/Infrastructure/Storage/Crypto.cs` (`LocalMasterKeyProvider`) |
| C9 | Payment webhook | anonymous POST `/api/webhooks/payments/demo` | `src/Api/Endpoints/OfficeEndpoints.cs`, `src/Infrastructure/Features/Commercial/CommercialServices.cs` |
| C10 | Optional AI | `IClassificationModel` (DEMO keyword model, private model port) | `src/Infrastructure/Features/Platform/PlatformServices.cs`, `src/Domain/Intelligence/Suggestions.cs` |
| C11 | Identity provider (OIDC) | external, managed (local: Keycloak 26.4) | `src/Api/Security/AuthSetup.cs`, `infra/local/keycloak/` |
| C12 | Migrator | one-shot, admin then `invoiceos_owner` | `src/Migrator/Program.cs`, `src/Infrastructure/Database/MigrationRunner.cs` |
| C13 | MF KSeF (external) | official C# client 2.11.0 | `src/KsefGatewayCore/SdkKsefAdapter.cs` (**never executed against MF**, see BUILD_STATUS.md) |

### What the code does not contain (affects every section)
- **No KMS-backed master key provider.** Only `LocalMasterKeyProvider` (`IsProductionGrade => false`) exists. The API refuses to start
  in `Production` without a production-grade provider (`src/Api/Program.cs`, check before `UseForwardedHeaders`). The **worker has no
  such check** (`src/Worker/Program.cs`). Gap G-1.
- ~~**No S3 blob store.**~~ Fixed (G-2): `S3BlobStore`, deployed by the AWS reference (see status table).
- **No AWS infrastructure-as-code** in the repository (`infra/` contains only `local/`). Network isolation, TLS between services,
  security groups, WAF and egress policy are therefore **not evidenced**. Gap G-3.
- **No metrics or traces** are emitted (no `Meter`/`ActivitySource`/OpenTelemetry). See docs/operations/observability.md.

## 2. Data flows and trust boundaries

```
 Browser (SPA) ──HTTPS, cookie __Host-ios + X-XSRF-TOKEN──► API/BFF ──TB2: SQL as invoiceos_app, tx-local RLS context──► PostgreSQL
     │                                                     │  │                                                          ▲
     └──TB1: OIDC code flow + PKCE (redirect)──► IdP ◄────┘  └──TB3: HMAC-signed HTTP──► Read GW / Write GW ──SQL as gw roles─┘
                                                                                          │
 Worker ──SQL as invoiceos_worker (claim via SECURITY DEFINER)──► PostgreSQL               └──TB4: official SDK over HTTPS──► MF KSeF
 Worker ──TB3: HMAC-signed HTTP──► Gateways
 Payment provider ──TB5: anonymous POST, HMAC signature over raw body──► API /api/webhooks/payments/demo
 API/Worker ──TB6: AES-GCM envelope (tenant key wrapped by master key)──► blob store
```

Trust boundaries:
- TB1: browser and IdP to BFF.
- TB2: application code to database. RLS limits query-scoping bugs. It does **not** stop a compromised runtime process, which can set its
  own context. This boundary is stated in the header comment of `0007_security.sql`.
- TB3: API/Worker to gateways (shared HMAC secret per gateway).
- TB4: gateways to MF.
- TB5: payment provider to API.
- TB6: process memory to storage at rest.

## 3. STRIDE by component

Every row gives: threat, mitigation and evidence, residual risk, and what remains for the pentest.

### 3.1 SPA + API/BFF (C1, C2, C11)

| STRIDE | Threat | Mitigation (code / test) | Residual risk | Pentest focus |
|---|---|---|---|---|
| S | Session theft or forgery | Cookie `__Host-ios`, `HttpOnly`, `Secure`, `SameSite=Lax`, absolute expiry `SessionHours` (default 10 h, clamped 1–24 h), no sliding (`AuthSetup.cs` `AddCookie`). Cookies are protected with a Data Protection key ring that is stored encrypted under the master key (`DataProtectionSetup.cs`). Test: `IT:Api/ApiHostingTests.Session_and_antiforgery_survive_across_api_instances_with_encrypted_key_ring`, `IT:Support/KeyRingEncryptionTests.Round_trips_without_plaintext_and_rejects_other_master_key_or_tampering`. | A stolen cookie is valid until it expires. There is no server-side session store, so a single session cannot be revoked. Logout only deletes the cookie (`/api/auth/logout`). Authorization is still re-read from the DB on every request (see E). | Cookie replay after logout; fixation; cookie scope on the real domain |
| S | Login without MFA, or as an unverified e-mail | `OnTokenValidated` requires an `amr` value in `MfaAmrValues` when `RequireMfa`, plus `email_verified=true` and `sub`. MFA may only be disabled in Development/Testing. `Auth:Mode=Dev` is refused outside Development/Testing (`AuthSetup.AddInvoiceOsAuth`). | **Untested**: no automated test signs in through a real OIDC provider. The `amr` contract depends on the IdP configuration (Keycloak realm in `infra/local/keycloak/`). The managed production IdP is not chosen. | Bypass MFA with a step-down or `amr` spoofing at the IdP; IdP misconfiguration |
| S | OIDC flow attacks | Authorization code + PKCE (`UsePkce = true`), `SaveTokens = false`, no userinfo call, fixed callback `/api/auth/callback`. Response mode and PAR are **not set explicitly**, so ASP.NET Core defaults apply (form_post response mode; PAR used if the provider advertises it). Not verified against the chosen IdP. `returnUrl` must be local (`/`, no `//`, no `\`). | Defaults may change with framework upgrades. Open-redirect protection is a hand-written check. | Open redirect via `returnUrl`; mix-up; state/nonce handling |
| T | CSRF on state-changing requests | Every non-GET/HEAD/OPTIONS `/api` request (except `/api/webhooks`) is checked against `Origin` (`PublicOrigin`) and must carry a valid antiforgery token in `X-XSRF-TOKEN` (`UseInvoiceOsRequestProtection`). The antiforgery cookie is `__Host-ios-af` with `SameSite=Strict`. Test: `IT:Api/ApiWorkflowTests.Unauthenticated_requests_are_rejected_and_csrf_is_enforced`. | A request with no `Origin` header still depends only on the token, which is intended. | Token binding to the session; login CSRF |
| T | XSS / content injection | Strict CSP without inline script or style, `frame-ancestors 'none'`, `nosniff`, `X-Frame-Options: DENY`, COOP/CORP, `Referrer-Policy: no-referrer`, `Cache-Control: no-store` on `/api` (`UseInvoiceOsSecurityHeaders`). Test: `IT:Api/ApiHostingTests.Spa_static_files_api_results_and_errors_all_carry_security_headers`. Downloads use an allowlisted content type (`RequestScope.SafeContentType`). | The React rendering of untrusted strings (supplier names, remittance text) was not reviewed in this document. | DOM XSS in the SPA; attachment rendering |
| T | Mass assignment / over-posting | Strict JSON number handling, `MaxDepth = 32`, typed request records (`Program.cs`). Kestrel body limit 2 MiB, multipart 210 MiB, 64 form values. | No reviewer has checked each endpoint for unexpected fields. | Fuzz all endpoints |
| R | A user denies an action | Append-only, per-tenant hash-chained audit log (`0001_foundation.sql` `app.audit_chain`, `reject_mutation` triggers), and an API verify endpoint (`POST /api/o/{id}/audit/verify` → `AuditService.VerifyAsync`). Tests: `IT:Database/TenantIsolationTests.Audit_chain_verifies_and_detects_tampering`, `...Original_documents_audit_and_versions_are_immutable_for_runtime_roles`. Restore drill: chain intact after `pg_restore` (docs/operations/drills/2026-12-restore-drill.md). | Any role with INSERT on `app.audit_log` (`invoiceos_app`, `invoiceos_worker`) can insert rows with **arbitrary `actor_user_id`/`actor_kind`**. The trigger only sets seq/at/hashes (`audit_chain`). A superuser can disable triggers and rewrite the chain, including the head; since migration 0029 such a rewrite is detected against external anchors (S3 Object Lock, COMPLIANCE) by `--verify-audit-anchors`, but only for entries already anchored (≤ 1 h window) and only when the verification is run. Gap G-4 (residual). | Forged actor attribution through any SQL-injection-like path |
| I | Cross-tenant data disclosure via the API | The office context (role, grants, kill switches) is rebuilt from the DB on every request (`RequestScope.ContextAsync` → `app.principal_context`). Errors map to 404 for not-found or forbidden (`ErrorHandling.cs`). Tests: `IT:Api/ApiWorkflowTests.Cross_tenant_access_through_the_api_is_not_found`, `IT:Database/TenantIsolationTests.*`. | IDOR across the many endpoints is only sampled by tests. | Full BOLA/IDOR sweep with two tenants and partial grants |
| I | Error or log leakage | `ErrorHandler` never echoes DB or external messages (except `P0001` codes that match `^[A-Z][A-Z0-9_]{2,60}$`). Production logs carry only type/code/trace. Audit details are size-limited and rejected if NIP/IBAN-like (`AuditDetails.EnsureSafe`). Test: `IT:Support/AuditDetailsTests.Hashes_and_ids_pass_bare_identifiers_do_not`. | Framework logs (`Microsoft.*` at Warning) can include request paths. Paths carry UUIDs, not NIPs, but no log allowlist filter exists. **Untested**: no test asserts on log output. | Log review under error injection |
| D | Request flooding | Fixed-window rate limits: 600/min per user or IP on `/api`, 30/min on `auth` and `upload`, 120/min on `webhook` (`AuthSetup` `AddRateLimiter`). `ForwardedHeaders` trusts **no** proxy by default (`Http:TrustedProxyNetworks`). | Without `TrustedProxyNetworks` behind a load balancer, every anonymous client shares the LB's IP partition. Limits are per instance, not global. **Untested.** | Rate-limit bypass and amplification; large uploads |
| E | Privilege escalation inside a tenant | Domain role ceilings mirrored in SQL (`app.role_company_ceiling`, trigger `company_grants_ceiling`). Membership revocation cascades to grants (`membership_revoke_cascade`). A revoked membership cannot be silently reactivated. Two-person approval for production sends and rules (`ApprovalWorkflow`). Tests: `IT:Database/TenantIsolationTests.Sql_role_ceiling_matches_domain_role_ceiling`, `...Grants_respect_role_ceiling_and_membership_revocation_cascades_immediately`, `IT:Api/ApiAutomateTests.Two_person_rules_postings_erp_export_and_confirmation`. | Office-level permissions are enforced in C# (`RequireOffice`), not in SQL. | Role confusion between `SecurityAdmin` and `Owner`; approval self-approval race |

### 3.2 Worker (C3)

| STRIDE | Threat | Mitigation (code / test) | Residual risk | Pentest focus |
|---|---|---|---|---|
| T | A stale worker writes after losing its lease | Leases with a monotonic fencing token. Every tenant transaction asserts the fence and holds a row lock until commit (`app.job_assert_fence`, `JobRunner.InTenant`). Tests: `IT:Database/JobsTests.Fencing_token_rejects_stale_worker_after_lease_expiry`, `...Worker_context_for_one_tenant_cannot_assert_another_tenants_job`. | External side effects (a KSeF send) cannot be fenced. Handled by the send ledger and reconciliation (3.4). | n/a (logic) |
| E | A job runs after revocation or kill switch | `job_assert_fence` re-checks office and company kill switches, connection status, epoch and expiry, and the requester's membership and grant. `claim_jobs` skips killed or archived companies. Test: `IT:Database/JobsTests.Kill_switch_requester_revocation_and_connection_epoch_stop_jobs`. | In-flight external calls are not recallable (DROP-ONE). | Race between revoke and claim |
| I | Cross-tenant claim | Claiming runs through `SECURITY DEFINER` `app.claim_jobs`. Handlers run with the job's own tenant context (`JobRunner.ContextFor`). | The worker role can claim **any** tenant's job by design (pooled deployment). A compromised worker sees all tenants. | Out of scope: requires host compromise |
| D | Starvation by one company | Fair claim ordering and per-kind limits (`claim_jobs` `fair` CTE, `app.job_kind_limits`). Test: `IT:Database/JobsTests.Claim_is_fair_across_companies_and_honours_per_company_kind_limits`. | Window limited to the 5000 oldest ready jobs. | Load test |
| D | Poison job | Bounded attempts → `DEAD`. Deferrals bounded at 1000 (`job_defer`). Test: `IT:Database/JobsTests.Failure_retries_with_backoff_then_dead_letters`. | DEAD jobs are not surfaced anywhere (`JobClient.StatsAsync` is unused). See observability gaps. | n/a |
| S | The worker starts with development key material in production | **Gap G-1**: no `IsProductionGrade` check in `src/Worker/Program.cs`. | A misconfigured production worker would use the local key provider. | Configuration review |

### 3.3 KSeF read/write gateways (C4, C5, C13)

| STRIDE | Threat | Mitigation (code / test) | Residual risk | Pentest focus |
|---|---|---|---|---|
| S | Caller impersonation | Every `/internal` route is POST-only. HMAC-SHA256 covers timestamp, method, path and body hash, with ±60 s tolerance (`KsefContracts/Contracts.cs` `GatewayAuth`, `GatewayEndpoints.UseGatewayPipeline`). Read and write gateways use separate secrets. Test: `IT:Gateways/GatewayFlowTests.Gateways_authenticate_every_request_and_recheck_authorization_themselves`. | Requests can be replayed inside the 60 s window. The per-attempt send ledger absorbs replays of sends (test: duplicate delivery in the same test class). The shared secret is symmetric and has no rotation tooling. Transport between services is plain HTTP in local compose; TLS/mTLS in AWS is not evidenced (G-3). | Replay of read calls; secret handling |
| E | A caller holding the HMAC secret sends an unapproved invoice | The write gateway re-checks in the DB the attempt state, fencing token, XML hash, approval and production gate (`app.gateway_check_submission`). Same test: `ATTEMPT_NOT_SUBMITTING`, `XML_HASH_MISMATCH`. | n/a | Attempt to bypass the check through alternative routes |
| E | Production send without authorization | Three independent gates. (1) `Gateway:AllowedEnvironments` must list `PROD`. (2) `Gateway:ReleaseAllowsProductionSends` (default false). (3) Per company `production_sends_enabled`, which needs a grant (`settings_prod_grant` CHECK) and two-person approval (`RequestProductionSendsAsync`). DEMO companies refuse. Tests: `UT:Gateways/GatewayCoreTests.Allowed_environments_are_exactly_what_is_configured`, `...Missing_or_invalid_settings_fail_closed`, `IT:Api/ApiAutomateTests.Production_sends_cannot_be_enabled_for_demo_company`. | **Untested** against MF TEST/PROD: no credentials (BUILD_STATUS.md). | Configuration drift |
| I | KSeF credential disclosure | The DB holds only gateway-sealed ciphertext (AES-256-GCM bound to tenant/company/connection/purpose, `Sealing.cs`). Runtime roles have **no** table privileges on `app.connection_secrets`. Access is only through `gateway_get_credential`, which re-checks status, epoch, expiry and kill switch. Revocation deletes the ciphertext (`app.revoke_connection`). Tests: `UT:Gateways/GatewayCoreTests.Round_trips_and_binds_ciphertext_to_its_context`, `...Rotation_keeps_old_ciphertext_readable_and_unknown_keys_fail`, `IT:Database/TenantIsolationTests.Gateway_roles_have_no_table_access_and_secrets_need_live_connection_epoch`. | Sealing keys come from configuration (`Gateway:CredentialKeys`), not KMS. No re-seal job exists after rotation. | Memory and secret exposure in the gateway host |
| I | Gateway health disclosure | `/health/ready` is public. It returns allowed environments and the `productionSends` flag (`GatewayEndpoints.cs`). | Low: exposes configuration. Should be on a private network only (G-3). | Reachability from outside |
| T | Hostile export package | Pairing by content hash; entry, decompression and ratio limits; links ignored (`ExportPackageReader.cs`). Tests: `UT:Gateways/GatewayCoreTests.Decompression_and_entry_limits_stop_hostile_packages`, `...Links_and_other_entry_types_are_ignored_and_reported`, `...Ambiguous_metadata_and_oversized_entries_are_not_imported`. | Real MF package format **unverified** (BUILD_STATUS.md assumptions). | MF TEST |
| D | MF rate limits and outage | Backoff honouring Retry-After (`UT:Common/CommonTests.Backoff_honours_retry_after_and_is_bounded`). Job deferral. Offline modes only with an operator-entered official declaration (`app.outage_declarations`). | Real MF limits unverified. | n/a |

### 3.4 Financial write integrity (billing to KSeF)

| STRIDE | Threat | Mitigation (code / test) | Residual risk |
|---|---|---|---|
| T | Duplicate issue after a timeout | The attempt is persisted (`Submitting`) before the network call. At most one open attempt per invoice (`submission_one_open` unique index, `0005_billing.sql`). Unknown outcome → `SubmittedUnknown` → reconciliation by element reference, then by content hash. **No blind resend** (`SubmissionProcessor.cs`). Tests: `IT:Gateways/GatewayFlowTests.Lost_response_is_an_unknown_outcome_resolved_by_hash_lookup_without_resending`, `...Request_lost_before_registration_is_proved_absent_and_returns_to_approved`, `UT:Common/CommonTests.Submission_state_machine_forbids_blind_resend`. | After 30 rounds, reconciliation stops with `invoice.reconcile_exhausted` and the invoice stays `SubmittedUnknown`. No API exists to re-trigger it (see incident response). `Platform:AbsenceProofMinutes` accepts 0 (`DependencyInjection.cs` `Math.Max(0, …)`), and tests use 0. A production value of 0 could declare absence before KSeF registered the invoice. Finding F-5. |
| T | Sending content other than what was approved | Approval is bound to version and XML SHA-256. The gateway re-checks it (`gateway_check_submission`). The worker re-hashes the stored XML before sending. Test: `IT:Api/ApiBillingTests.Draft_validate_approve_and_submit_fail_closed_without_gateway`. | n/a |

### 3.5 PostgreSQL with RLS (C6, C12)

| STRIDE | Threat | Mitigation (code / test) | Residual risk | Pentest focus |
|---|---|---|---|---|
| I/T | Query scoping bug leaks or alters another tenant | Every company-scoped table has RLS `ENABLE` + `FORCE` with a `tenant_company` policy. Control-plane tables have their own policies (`0007_security.sql`). Context is set only with `set_config(..., true)` (transaction-local, `Db.ApplyContextAsync`). Tests: `IT:Database/TenantIsolationTests.Tenant_a_cannot_read_or_write_tenant_b_data`, `...Company_without_grant_is_invisible_within_the_same_tenant`, `...No_context_means_no_rows_and_context_does_not_leak_across_pooled_transactions`. Restore drill: 56 app tables RLS-enabled, 49 forced, 0 rows without context, spoofed company id → 0 rows (docs/operations/drills/2026-12-restore-drill.md). | RLS is not a defence against a compromised runtime process (stated in `0007_security.sql`). The 7 RLS-enabled but not forced tables (`jobs`, `job_fairness`, `job_kind_limits`, `outage_declarations`, `payment_webhook_events`, `telemetry_daily`, `dataprotection_keys`) are visible to their owner, and some have `USING (true)` policies for runtime roles. `payment_webhook_events` (tenant id, event type) is readable by any runtime role across tenants. | Context forgery via any injection; `SECURITY DEFINER` function review |
| E | Runtime role escalates | Runtime roles are `NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOINHERIT` (`bootstrap_roles.sql`). `REVOKE CREATE ON SCHEMA public`. Deny-by-default grants, no DELETE on business tables. Test: `IT:Database/TenantIsolationTests.Runtime_roles_are_not_superuser_and_cannot_bypass_rls_and_all_tenant_tables_are_forced`. | Many `SECURITY DEFINER` functions (all `SET search_path = pg_catalog, app`) take tenant ids as parameters. `gateway_*` functions trust the caller-supplied tenant/company, because the gateway roles have no context of their own. | Review every `SECURITY DEFINER` function for parameter trust |
| T | Altered migration or partial migration | Forward-only, SHA-256-checksummed, one transaction per migration, under an advisory lock (`MigrationRunner.cs`). Test: `IT:Database/TenantIsolationTests.Migrations_are_recorded_and_rerun_is_a_noop_with_checksums`. Drill: failing migration rolled back, `schema_migrations` unchanged; edited migration refused (drill doc). | Earlier migrations in the same run stay committed (drill shows `0017` applied, `0018` rolled back). | n/a |
| D | Long queries or idle transactions | Role-level `statement_timeout` (app 30 s, worker 300 s, gateways 10 s) and `idle_in_transaction_session_timeout` (`bootstrap_roles.sql`). | No connection-pool limits are documented per deployment. | Load test |
| I | Backup leaks everything | **Gap**: backup encryption and access depend on the platform (not in repo, G-3). The drill shows a role subject to FORCE RLS cannot produce a full dump. A superuser or BYPASSRLS identity is required (runbooks). | Backups contain every tenant. | n/a |

### 3.6 Object storage and master key (C7, C8)

| STRIDE | Threat | Mitigation (code / test) | Residual risk |
|---|---|---|---|
| I | Blob read at rest | Per-tenant 256-bit data key wrapped by the master key (`TenantKeyRing`). Per-object key via HKDF over the binding `tenant|company|object`. Chunked AES-256-GCM, AAD with chunk index and final flag (`ObjectCipher`). Tests: `IT:Database/StorageTests.Encrypted_roundtrip_large_object_and_ciphertext_does_not_contain_plaintext`, `...Other_tenant_cannot_resolve_or_decrypt_and_tampering_or_swapping_is_detected`, `...Company_not_in_scope_cannot_store_objects`. | `ObjectCipher` is a **custom composition** of standard primitives (AES-GCM, HKDF) with a hand-written framing format. CLAUDE.md says "no custom crypto". This needs independent cryptographic review. Finding F-6. |
| I | Master key compromise | Key held outside the DB. The API refuses a non-production-grade provider in `Production`. | **Gap G-1**: no KMS provider exists. Update: G-1 fixed (KMS provider). Master-key switch is supported since migration 0027: retired keys are decrypt-only and the worker re-wraps `app.tenant_keys`; Data Protection keys are not re-wrapped (they expire). After a compromise the old key must stay configured until re-wrap completes, so the attacker window lasts until then; tenant data keys can be rotated; existing objects are re-encrypted hourly onto the new key (0032), and retired keys are destroyed after the configured grace period. |
| T | Swapping ciphertext between objects/tenants | AAD binding (see tests above). | n/a |
| D/I | Crypto-shredding and erasure | `tenant_keys.status = 'DESTROYED'` is honoured on read (`TenantKeyRing.KeyAsync`). Office erasure deletes the office's keys (0030). After a tenant key rotation the worker re-encrypts objects onto the active key with two hash checks and a compare-and-swap that may change only `storage_key`/`key_id` (0032), then, when `Platform:TenantKeyDestructionGraceDays` is set, sets `DESTROYED` and clears the wrapped key of retired keys no live object references. Runtime roles still have no UPDATE on `tenant_keys` or `objects`; all of this runs in worker-only definer functions. Tests: `IT:Database/KeyRetirementTests` (4). | Destruction is disabled until the grace period is decided. Database backups keep a destroyed key's wrapped bytes until they expire. Re-encryption is the worker's job: a compromised worker process could rewrite blobs, but the plaintext hash recorded at import is checked on every read. |

### 3.7 Payment webhook (C9)

| STRIDE | Threat | Mitigation (code / test) | Residual risk |
|---|---|---|---|
| S | Forged event | Stripe-style `t=…,v1=HMAC-SHA256` over the raw body, 300 s tolerance, constant-time compare (`StripeStyleSignature`). DEMO events can only touch DEMO offices. Endpoint 404 unless a DEMO provider is configured. Body ≤ 64 KiB. Rate limit `webhook`. Test: `IT:Api/ApiOperationsTests.Demo_checkout_activates_subscription_and_forged_webhooks_are_rejected`. | No live provider adapter exists. `provider = 'STRIPE'` is only an enum value. |
| T | Replay or out-of-order | Inbox unique on `(provider, event_id)`. Older events never overwrite newer ones (`last_event_at <= OccurredAt`). | **Defect F-1**: the inbox row is committed in one transaction and the subscription update runs in another (`WebhookService.ProcessAsync`). If processing fails after the insert (DB error, crash), the provider's retry is answered `DUPLICATE`, and the event is never applied (`processed_at` stays NULL). Nothing re-processes unprocessed inbox rows. |
| I | Card data | Hosted checkout only. No card fields in the schema (`0006_commercial.sql`). | n/a |

### 3.8 Optional AI (C10)

| STRIDE | Threat | Mitigation (code / test) | Residual risk |
|---|---|---|---|
| I | Raw documents sent to an external model | No external model adapter exists. The DEMO keyword model is local. `UnconfiguredPrivateModel` fails closed (`AI_PROVIDER_NOT_CONFIGURED`). Input is redacted (`SuggestionGuard.Redact`). AI is off by default (`company_settings.ai_enabled=false`). Tests: `UT:Common/CommonTests.Redaction_removes_identifiers_and_amounts`, `IT:Api/ApiOperationsTests.Ai_is_off_by_default_and_demo_model_only_suggests`. | A future private-model adapter must be reviewed before enabling. |
| T/E | Prompt injection leads to writes | Model output is strict JSON, chart-bound, injection-rejected, with abstention. Suggestions only. No write privileges (`UT:Common/CommonTests.Ai_output_is_validated_injection_rejected_and_abstention_respected`). | n/a |

### 3.9 Import parsers (cross-cutting tampering and DoS)
XXE/DTD/billion-laughs, size caps, ZIP bomb/traversal/entry count, CSV formula neutralization and UTF-8 strictness are covered by
`UT:Imports/ImportHardeningTests.*` (for example `Xml_with_dtd_or_external_entity_is_rejected`, `Zip_bomb_is_rejected_by_ratio_and_size`,
`Csv_formula_injection_is_neutralized_in_text_cells`) and `UT:Imports/ErpImportCorrectnessTests.*`. Export CSV cells are neutralized by
`Csv.Cell` (`PlatformServices.cs`). Residual: only the formats listed in docs/formats are supported, and vendor formats fail closed.

## 4. Findings and gaps raised by this model

Status after follow-up work (2026-12-09; each fix has a test): **G-1 fixed** (`AwsKmsMasterKeyProvider`, `ProductionGuards` enforced by API and worker; `AwsKmsMasterKeyProviderTests`, `ProductionGuardsTests`). **G-3 partly addressed** (`infra/aws` Terraform, validated and tested with `terraform test`, never applied; remaining items in `infra/aws/README.md`). **F-1 fixed** (claim with expiry + processed mark in the business transaction, migration 0018, `WebhookInboxTests`). **F-5 fixed** (Production refuses an absence-proof delay under 30 minutes). **F-7 fixed** (`/health/ready` returns only `{status}`). **F-9 fixed** (references corrected; `docs/security/THREAT_MODEL.md` redirect kept because applied migrations are immutable). **F-11 (new) fixed:** the webhook inbox policy was `USING (true)`, so any tenant session could read every office's billing event ids; migration 0019 limits it to the system context and the event's own tenant, with FORCE RLS. **G-2 partly addressed:** `IBlobStore.DeleteAsync` exists (filesystem store on EFS, as deployed by `infra/aws`; idempotent, confined to the root, tested); no S3 adapter (not needed for the EFS reference deployment). Since migration 0023 the worker uses it to erase blobs of expired exports (`RetentionTests`); retention and erasure of documents, invoices and offboarded tenants still need legal periods and are not implemented. **F-10 fixed:** server-side sessions in `app.user_sessions` (migration 0021) checked on every `/api` request; logout revokes the session, `POST /api/auth/logout-all` revokes all of the user's sessions, a disabled account is refused (`SessionRevocationTests`). **G-4 partly fixed:** migration 0022 adds `audit_actor_bi`; for `invoiceos_app`/`invoiceos_worker` the actor must equal the transaction context, the API role may write only `user` (with a user) or `webhook` (without) entries, the worker only `worker` entries, and a named actor must be a member of the tenant (`AuditActorBindingTests`). Residual: a role able to run arbitrary SQL can still set its context to another member of the same tenant. **G-4 anchor added (migration 0029):** the worker verifies each tenant's new chain segment and writes the head to an S3 Object Lock bucket in COMPLIANCE mode (write-once with If-None-Match, worker IAM without delete, bucket policy denying deletion and lock changes; `infra/aws/audit_anchor.tf`); a chain that does not verify is not anchored and raises an alarm; `--verify-audit-anchors` detects a rewrite that recomputes every hash (`AuditAnchorTests`, `S3AnchorSinkTests` against LocalStack, Terraform test `audit_anchors_are_write_once_and_worker_cannot_delete`). Production refuses to start the worker without a WORM sink. Residual: entries newer than the last anchor (up to one hour) are protected only by the chain itself, and the verification must be run (runbook §2.2). **F-8 fixed:** `app.audit_verify_current()` (SECURITY DEFINER) verifies the whole chain of the caller's tenant regardless of company scope; runtime roles can no longer call `app.audit_verify(uuid)`. F-6 remains open.

| Id | Severity (proposed) | Finding | Where |
|---|---|---|---|
| G-1 | High (release blocker for hosted prod) | No KMS-backed `IMasterKeyProvider`. The worker has no production-grade check. | `src/Infrastructure/DependencyInjection.cs`, `src/Worker/Program.cs` |
| G-2 | High → Low | Fixed in code: `IBlobStore.DeleteAsync` (filesystem, used by retention, erasure and re-encryption) and `S3BlobStore` (write-once, SHA-256 checksums, missing = not found; `S3BlobStoreTests` against LocalStack). The AWS reference deploys it (`infra/aws/storage.tf`: SSE-KMS `data` CMK, versioned, TLS-only, SSE-KMS-only bucket policy; api Get/Put/List, worker also Delete, both limited to `objects/`; Terraform test `objects_live_in_a_private_kms_encrypted_versioned_bucket`). Not run against AWS. | `src/Application/Common/Ports.cs` `IBlobStore`, `src/Infrastructure/Storage/S3BlobStore.cs` |
| G-3 | High | No AWS IaC. Network isolation, TLS between API/Worker and gateways, private health endpoints and backup encryption are unevidenced. | `infra/` |
| G-4 | Medium → Low | Actor fields bound to the verified context (0022); hash-chain heads anchored hourly to S3 Object Lock (0029). Residual: un-anchored last hour; same-tenant context spoofing by a role with arbitrary SQL. | `0001_foundation.sql` `audit_chain`, `0007_security.sql` grants |
| F-1 | Medium | Webhook inbox insert and processing are not atomic, so a failed processing is lost as `DUPLICATE` on retry. | `CommercialServices.cs` `WebhookService.ProcessAsync` |
| F-5 | Medium | `AbsenceProofMinutes` accepts 0, so a misconfiguration can declare absence immediately. | `DependencyInjection.cs` |
| F-6 | Medium | Custom chunked AEAD framing (`IOS1`) needs independent crypto review. | `Crypto.cs` `ObjectCipher` |
| F-7 | Low | Public gateway `/health/ready` discloses environments and the production-send flag. | `GatewayEndpoints.cs` |
| F-8 | Fixed | `app.audit_verify_current()` (0029) verifies independent of caller RLS; `app.audit_verify(uuid)` revoked from runtime roles (`AuditAnchorTests`). | `0001_foundation.sql` |
| F-9 | Info | Dangling references: `0007_security.sql` points to `docs/security/THREAT_MODEL.md` (this file is `docs/security/threat-model.md`). `MigrationRunner.cs` points to `docs/runbooks/MIGRATIONS.md` (migration policy is in `docs/operations/runbooks.md`). | comments only |
| F-10 | Medium | No server-side session revocation. Logout does not invalidate a copied cookie before expiry. | `AuthSetup.cs` |

## 5. Pentest scope required before release (not performed)
1. Authenticated BOLA/IDOR sweep of every `/api/o/{officeId}/c/{companyId}/...` route with two tenants and partial grants.
2. OIDC integration against the chosen managed IdP: MFA enforcement, `amr` handling, logout, session lifetime, open redirect.
3. CSRF/CORS/CSP verification on the deployed domain. DOM-XSS review of the SPA.
4. Upload fuzzing (XML, ZIP, CSV, camt.053) for memory and CPU exhaustion.
5. Network-level: reachability of gateways, health endpoints, DB and blob store from the internet and from the API subnet. TLS everywhere.
6. Review of all `SECURITY DEFINER` functions (`0007`, `0008`, `0010`, `0012` migrations) for parameter trust and search_path.
7. Cryptographic review of `ObjectCipher`, `SealingKeyRing`, `MasterKeyXmlEncryptor` and the key lifecycle.
8. Webhook replay and race testing against the real provider sandbox, once authorized.
9. Live KSeF TEST verification of the SDK adapter, which has never been executed against MF.
