# 02 — Architecture and engineering contracts

## ADR summary
- A01: modular monolith with separate worker and KSeF adapter, same language/runtime. Split trust boundaries, not business modules for fashion.
- A02: supported .NET LTS, official CIRFMF SDK behind port; check NuGet feed, licence and target framework, pin verified release/commit. PostgreSQL + EF Core/Npgsql. React TypeScript Vite static SPA, ASP.NET BFF serves static assets and API; secure cookies, OIDC, CSRF. Avoid separate Next.js server unless SSR demonstrably needed.
- A03: no model at runtime, no external LLM, read-only by design. Later use independent evaluation before adding AI.
- A04: pooled DB with defense in depth, private object storage, scope-aware encryption. Separate customer data plane interface; physical isolation paid tier later. Do not market zero-knowledge: server must process plaintext inside authorized workload.
- A05: at-least-once durable jobs and transactional outbox; no exactly-once promises across systems. PostgreSQL queue initially; SQS after measured need. No Redis as source of truth.
- A06: EU deployment, AWS Frankfurt reference, one region multi-AZ when production; vendor/region choice revisited after DPA and cost review.

## Topology
```mermaid
flowchart TD
  U[Accountant browser] --> W[WAF / TLS ingress]
  W --> B[Same-origin API + BFF]
  B --> ID[OIDC provider]
  B --> DB[(Private PostgreSQL)]
  B --> S[(Private encrypted object storage)]
  DB --> WK[Worker: import/reconcile]
  WK --> S
  WK --> DB
  WK --> G[KSeF read gateway]
  G --> V[Scoped secret / KMS]
  G --> K[Authorized KSeF environment]
  B --> M[Redacted metrics + audit]
  WK --> M
```
In mock mode no network route to KSeF; TEST is a separate account/environment and manually enabled. PROD is a future independently reviewed deployment. Gateway has no write route in MVP; ideally separate role and process with no submission method in exposed port. Storage links not public. Browser receives only scoped view data, never KSeF credentials or general storage access. Control-plane billing and customer data have separate permissions; central telemetry limited to counts, durations, opaque identifiers. A later BYOC data plane can poll signed/versioned job descriptors and report minimal telemetry; configuration changes that affect execution must be approved by customer. Do not build BYOC now.

## Repository target
```
src/InvoiceOS.Api/          # HTTP boundary, auth, BFF
src/InvoiceOS.Domain/       # money, invoice, matching, rules, invariants
src/InvoiceOS.Application/  # use cases and ports, authorization context
src/InvoiceOS.Infrastructure/ # SQL, objects, outbox, OIDC integration
src/InvoiceOS.Worker/       # import/reconcile jobs, scheduling
src/InvoiceOS.KsefGateway/  # official SDK integration; read only first
src/InvoiceOS.Web/          # React + TS
 tests/Unit/ tests/Integration/ tests/Contract/ tests/E2E/ tests/Performance/
 infra/local/ infra/aws/ docs/ prompts/
```
No circular dependencies: Domain has no IO; Application depends on Domain and interfaces; Infrastructure implements ports; composition roots wire dependencies. Gateway cannot be called by untrusted browser. Avoid generic repository abstractions over every table and excessive event sourcing. Use explicit SQL where query plan matters. Modular namespaces: identity, documents, reconciliation, rules, audit, integrations, jobs. API DTOs separate from EF entities. OpenAPI generated and tested, do not expose internal XML/secret models.

## Domain model and isolation
Tenant = office organization; company = legal entity handled by office. All company data keyed by `(tenant_id, company_id, id)` with composite FKs to enforce scope. Membership/grants include company access and action. UUID opaque IDs not security controls. Company NIP is business identifier, not authorization credential; same NIP could appear in separate tenants, never deduplicate globally. Time store UTC instants; document date and tax/accounting period use explicit local dates, Europe/Warsaw when relevant. Do not equate time of sync with issue/receipt date.

| Entity | Important fields / invariants |
|---|---|
| tenants, companies, memberships, grants | status, role, allowed actions, effective times; scope-aware keys |
| source_connections | env, capability, reference to secret, sync state, grant status; no secret values |
| source_imports | source, SHA-256, parser/schema version, covered period, source completeness, counts, lifecycle |
| source_documents | scope, opaque ID, storage pointer, checksum, source type, immutable original, received timestamp, retention class |
| invoices | normalized immutable snapshot reference, KSeF number optional, invoice number, issuer, dates, currency, totals, type, correction link |
| invoice_lines | exact decimal values, source field paths, optional values and tax category |
| erp_records | import id, external record key, status, references, period, amount/currency, source evidence |
| reconciliation_runs | source snapshots, scope, rule version, cutoff, completeness; immutable outcome |
| findings | stable fingerprint, type, severity, evidence, status; no guessed fixes |
| review_actions | actor, action, reason, timestamp, expected row version |
| rule_versions | effective period, scope, typed predicates/actions, approver, tests; immutable active versions |
| sync_checkpoints | connection/context/subject/time filter, HWM and continuation, lease/fencing token |
| jobs/outbox | scope, task type, payload reference, idempotency key, attempts, lease, next run, status |
| audit_events | actor, scope, action, target opaque id, event time, result, request correlation; minimal metadata |

Database constraints: unique `(tenant_id, company_id, source_system, external_id)` where authoritative; KSeF number unique within scoped canonical document (multiple observations may link to same document). Same supplier invoice number alone not a unique identifier. Never delete or overwrite originals to resolve duplicates. Use `numeric` appropriate precision after schema review and C# decimal with checked operations; exact currency codes, explicit rounding policy. Preserve lexical original when audit requires. No JSON blob as substitute for primary invariants. Correction is a separate document with relationship, not mutation.

## RLS reference pattern (not executed migration)
```sql
ALTER TABLE invoice ENABLE ROW LEVEL SECURITY;
ALTER TABLE invoice FORCE ROW LEVEL SECURITY;
CREATE POLICY invoice_scope ON invoice TO invoiceos_runtime
USING (tenant_id = NULLIF(current_setting('app.tenant_id', true),'')::uuid
   AND company_id = NULLIF(current_setting('app.company_id', true),'')::uuid)
WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true),'')::uuid
   AND company_id = NULLIF(current_setting('app.company_id', true),'')::uuid);
```
Set transaction-local context via parameterized `set_config(..., true)` after checking authenticated membership; query runs in same transaction/connection. No session-level leakage with connection pooling. Missing context fails closed. Separate privileged migration role; runtime is not owner, no superuser/BYPASSRLS, no unrestricted function, no unsafe raw SQL, no arbitrary execution. RLS with a writable context variable does not defend against an already fully compromised DB runtime or SQL injection; it is one layer. Office dashboard aggregate runs only across verified grants, preferably per-company scoped queries initially. Tests must exercise real DB with runtime role and connection reuse. Worker claim and scope resolution must be carefully designed: restricted dispatcher may enumerate opaque job ids only, worker loads verified scope from trusted persisted jobs, rechecks revoked grant and uses per-company context. No generic cross-tenant database reader.

## Read-only KSeF port
`IKsefReadPort`: capabilities, authenticate in authorized context, start invoice export, poll status, download encrypted export parts, close/revoke if supported. Names are internal intent, not asserted API method names. Map only from pinned official OpenAPI/SDK. No `SendInvoice`/write interface in MVP. Separate `IErpReadPort`, `IDocumentStore`, `IJobQueue`, `IClock`, `IAuditWriter` and `ICryptoKeyProvider`. Fake adapter supports deterministic error scenarios and asynchronous statuses; never silently falls back to fake in real mode.

Official MF documentation recommends encrypted invoice exchange, batch export and high-water-mark incremental synchronization [S01–S04]. Implement per connection + scope + subject type cursor; use `PermanentStorageHwmDate` and exact truncation/pagination semantics from pinned docs, not local clock. Validate package metadata/hash/size, expiry of URLs and trusted destinations, decrypt using SDK, bound decompression and XML parsing. Store docs and observations idempotently; do not advance cursor until all required records and metadata persist, handle truncated windows and overlap per docs, re-run deduplicated. Object storage/DB are separate systems: staging upload, checksum validation, idempotent finalize, orphan cleanup and recovery. No cursor update until durable object and DB rows committed. Do not promise complete coverage when source access or date filter incomplete.

Respect effective rate limits returned by current API where supported; enforce per auth context and endpoint, global fairness, backpressure, bounded concurrency, exponential backoff+jitter, Retry-After, dead-letter review. On authorization failure pause and alert, not endless retries. Never rotate credentials or IPs to evade limits. Real endpoint host allowlist set outside app; prohibit arbitrary user-supplied URLs. Official export signed URLs may use distinct hosts; validate documented destinations dynamically via reviewed policy, do not permit arbitrary redirect/SSRF. Certs Type 1 auth and Type 2 offline differ. MF now says tokens will remain available, but verify applicable law and SDK before implementation [S05]; prefer delegated read-only credentials; no collection of personal qualified signature credentials.

## State machines
Import: Received -> Quarantined -> Validated -> Persisted -> Reconciled. Terminal Failed/Unsupported/Rejected; retry only recoverable steps with same idempotency key. Acknowledge queue only after commit. Job lease with fencing prevents stale worker writes; recover expired jobs. Read-only finding: Open -> InReview -> Resolved / Dismissed (reason+actor), Reopened on changed evidence. Resolution in Guard does not mean external ledger changed.

Future billing (not implemented): Draft -> Validated -> Approved -> Queued -> SubmittedUnknown/Submitted -> Accepted or Rejected -> Reconciled. Outbox stores immutable approved payload hash and idempotency key before send. On timeout, treat outcome unknown, query status/reference/hash and reconcile before retry; if not resolvable, human intervention, never blind retry. Persist UPO and official identifiers. Corrections and offline modes independently specified by current law, no fallback outside KSeF without approved policy. ERP posting future: approval bound to immutable version; status pending until external confirmation, correction/reversal not destructive delete.

## API conventions
`/api/v1/companies/{companyId}/imports`, `/reconciliation-runs`, `/findings`, `/findings/{id}/review`, `/coverage`; office scope from verified membership. POST creates job and returns 202 plus opaque job id, idempotency key scope and payload digest; same key/different digest -> 409. Cursor pagination with stable keys; bounded limit, filter and sort allowlist. Error responses RFC Problem Details with non-sensitive correlation IDs. Mutations require CSRF/session and optimistic version checks. Downloads streamed or short-lived authorized links, no document names/NIP in URL. Unauthorized cross-company objects return consistent not-found policy. No real network calls or production hosts until gate.

## V4.1 trust contracts
Use a separate gateway task identity and read-only KSeF grant scoped to the legal entity; no submission capability in MVP, even if SDK exposes it. Verify the actual MF grant semantics before enabling connection; egress host restrictions alone do not prevent writes to a shared API host. API cannot retrieve vault credentials. Worker cannot select arbitrary secret identifiers; gateway resolves trusted company connection and validates operation, environment, grant version and scope. Store object references in scoped DB; independently validate scope at storage access. Pooled DB RLS is not isolation against compromised shared runtime; document blast radius, require explicit buyer risk acceptance or physically isolated data plane. Define a scope revocation epoch checked at job claim, before external IO and before persistence/notification, cancel/pause jobs and invalidate relevant sessions; in-flight calls cannot always be recalled. No broad cross-tenant key-decrypt role without an explicit threat/risk review. Test tenant isolation for API, SQL, file links, async jobs, exports, audit and restore.
