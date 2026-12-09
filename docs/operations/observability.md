# Observability: dashboards and alerts specification (Drop One)

Status: specification (2026-12-09), derived from what the code emits **today**. Each signal is marked:
- **EMITTED**: exists in code now (file reference given).
- **DERIVABLE**: not emitted as telemetry, but can be computed from database state with the SQL given (poll as a read-only monitoring
  identity).
- **GAP**: neither. Needs code.

Important baseline: the code emits **no metrics and no traces**. There is no `System.Diagnostics.Metrics.Meter`, no `ActivitySource`
and no OpenTelemetry exporter in `src/`. Logging uses the default `Microsoft.Extensions.Logging` console provider with
message templates (no JSON formatter configured). Latency targets below cannot be measured in production until O-1 is done.

## 1. What is emitted today

### 1.1 Health endpoints (EMITTED)
| Process | Endpoint | Semantics | Code |
|---|---|---|---|
| API | `GET /health/live` | process up, always 200 | `src/Api/Program.cs` |
| API | `GET /health/ready` | `SELECT 1` via the app role; 200 `ready` or 503 `database_unavailable` | `src/Api/Program.cs` |
| Read/Write gateway | `GET /health/live` | always 200 | `src/KsefGatewayCore/GatewayEndpoints.cs` |
| Read/Write gateway | `GET /health/ready` | gateway DB ping (+ simulator DB ping when DEMO is enabled); body includes `environments` and `productionSends` | same |
| Worker | — | **GAP O-2**: no HTTP endpoint and no liveness signal. `JobClient.StatsAsync` (`app.job_stats()`) exists but nothing calls it. | `src/Infrastructure/Jobs/JobQueue.cs` |

Readiness does not check the blob store, the master key provider or gateway reachability from the API (GAP O-3).

### 1.2 Log events (EMITTED; templates are the contract for log-based metrics)
| Event (template) | Level | Source | Usable as |
|---|---|---|---|
| `Unhandled {Type} code={Code} trace={Trace}` | Error | `src/Api/Http/ErrorHandling.cs` | API 5xx count by code |
| `Request failed {Status} code={Code} trace={Trace}` | Information | same | API 4xx by code (e.g. `CSRF_INVALID`, `ORIGIN_REJECTED`, `NOT_FOUND`) |
| `Job {Id} {Kind} completed in {Ms} ms (fenced={Ok})` | Information | `src/Infrastructure/Jobs/JobRunner.cs` | job duration and throughput by kind; `fenced=False` = completion lost the lease |
| `Job {Id} {Kind} failed code={Code} permanent={Permanent} → {Status}` | Warning | same | job failures by kind/code; `→ DEAD` |
| `Job {Id} {Kind} deferred {Seconds}s ({Status})` | Information | same | KSeF polling and backpressure |
| `Job {Id} {Kind} lost its lease; cancelling` | Warning | same | lease loss |
| `Job {Id} terminal-failure bookkeeping failed: {Type}` | Warning | same | bug indicator |
| `Scheduler enqueued sync={Sync} recurring={Recurring}; expired exports={Expired}` | Information | same (`JobScheduler`) | scheduler heartbeat (only logged when > 0) |
| `Worker {WorkerId} started` / `Worker round failed: {Type}; backing off` | Info / Warning | `src/Worker/WorkerLoop.cs` | worker restarts, DB outages |
| `Rejected unauthenticated gateway request on {Path}` | Warning | `GatewayEndpoints.cs` | HMAC failures (possible attack or secret drift) |
| `Unhandled gateway error {Type} on {Path}` | Error | same | gateway 5xx |
| `Unexpected {Type} during send of attempt {Attempt}` | Warning | same | send-path faults |
| `Send for attempt {Attempt} ended with unknown outcome ({Type})` | Warning | `src/KsefGatewayCore/SdkKsefAdapter.cs` | **unknown outcomes** (MF path) |
| `Export {Reference} unpacked with {Issues} integrity issues` | Warning | same | KSeF package integrity |
| `UPO not yet available for element {Element} (HTTP {Status})` | Information | same | UPO lag |
| `Closing session failed with {Code}; will retry` / `Session sweep skipped: {Type}` | Warning | `src/KsefGatewayCore/GatewayApp.cs` | write-session hygiene |
| `Purged {Count} expired export operations` / `Export purge skipped: {Type}` | Info / Warning | same | 24 h export retention working |

Logging rules visible in code: no payloads, NIP, IBAN or tokens. Exceptions are logged with stack traces **only** in
Development/Testing (`ErrorHandler`). No test asserts on log output (GAP O-4).

### 1.3 Business and audit state (DERIVABLE from the database)
The audit log (`app.audit_log`) records every security and financial action (e.g. `security.company_kill_switch_on`,
`invoice.reconcile_exhausted`, `invoice.ksef_accepted`, `membership.revoked`, `data.export_downloaded`). It is queryable but is not
streamed as events.

## 2. Dashboards

### D1: Service health (per environment)
| Panel | Source | Status |
|---|---|---|
| API/gateway readiness (up/down per instance) | synthetic probe of `/health/ready` | EMITTED |
| API request rate, error rate (4xx/5xx by `code`), p50/p95/p99 latency per route | ASP.NET Core metrics (`Microsoft.AspNetCore.Hosting` meter) exported via OpenTelemetry | **GAP O-1** (built-in meters exist in the framework, but no exporter is configured) |
| API 5xx by code | log query on `Unhandled … code=` | EMITTED (logs) |
| Rate-limit rejections (429) | framework metrics | GAP O-1 |
| DB connections per role, CPU, storage, replication lag | platform (RDS/CloudWatch) | GAP O-5 (no IaC) |

### D2: Jobs and outbox
| Panel | Source | Status |
|---|---|---|
| Queue depth and oldest ready job by kind | `SELECT status, kind, count(*), min(created_at) FROM app.jobs WHERE status IN ('QUEUED','RUNNING','DEAD') GROUP BY 1,2` (= `app.job_stats()`, executable by `invoiceos_worker`) | DERIVABLE |
| Ready-job age (now − `run_after` of oldest QUEUED with `run_after <= now()`) | SQL on `app.jobs` | DERIVABLE |
| Expired leases still RUNNING | `count(*) WHERE status='RUNNING' AND lease_expires_at < now()` | DERIVABLE |
| Completions, failures, deferrals per kind; job duration p95 | log events in §1.2 | EMITTED (logs) |
| DEAD/FAILED in last 24 h by kind and `last_error_code` | SQL | DERIVABLE |

### D3: KSeF and billing (financial safety)
| Panel | Source | Status |
|---|---|---|
| Open attempts by state (`Submitting`, `SubmittedUnknown`, `Submitted`) and age | `SELECT state, count(*), min(started_at) FROM app.submission_attempts WHERE state IN ('Submitting','SubmittedUnknown','Submitted') GROUP BY 1` | DERIVABLE |
| Reconciliation exhausted (human needed) | `SELECT count(*) FROM app.audit_log WHERE action = 'invoice.reconcile_exhausted' AND at > now() - interval '1 day'` (admin) | DERIVABLE |
| Accepted / Rejected / ProvedAbsent per day | `app.submission_attempts` | DERIVABLE |
| Offline-issued invoices approaching deadline | `SELECT count(*) FROM app.invoices WHERE status='OfflineIssued' AND offline_deadline <= current_date + 1` | DERIVABLE |
| Connections in `ERROR`/`EXPIRED` or expiring in < 14 days | `app.connections` (also used by `TodayService`, `PlatformServices.cs`) | DERIVABLE |
| Sync freshness: `last_success_at` age per active read connection | `app.connections.last_success_at` | DERIVABLE |
| Gateway HMAC rejections | log event | EMITTED (logs) |
| Production-send configuration per gateway | `/health/ready` body `productionSends`, `environments` | EMITTED |
| KSeF call latency / 429 rate | — | **GAP O-6** (the gateway adapter has no timing or metrics) |

### D4: Security
| Panel | Source | Status |
|---|---|---|
| Kill switches active (office/company) | `SELECT count(*) FROM app.companies WHERE kill_switch`, `app.offices WHERE kill_switch` | DERIVABLE |
| Security audit actions per day (`security.*`, `membership.*`) | `app.audit_log` | DERIVABLE |
| Audit-chain verification result per tenant (scheduled) | **GAP O-7**: no scheduled verification; only on-demand `POST /audit/verify` | GAP |
| Login failures by reason (`MFA_REQUIRED`, `EMAIL_NOT_VERIFIED`, `USER_DISABLED`, `LOGIN_FAILED`) | only visible as redirects `/login?error=…`; not logged | **GAP O-8** |
| CSRF/origin rejections | `Request failed 400 code=CSRF_INVALID` / `403 ORIGIN_REJECTED` log events | EMITTED (logs) |
| Webhook outcomes (`REJECTED`, `DUPLICATE`, unprocessed inbox rows) | `app.payment_webhook_events` (`processed_at IS NULL` older than 5 min = defect F-1 symptom) | DERIVABLE |

### D5: Product and commercial (aggregate)
`app.telemetry_daily` (day, metric, count; no tenant) and `app.usage_monthly`. DERIVABLE.

## 3. Alerts

Thresholds are **proposals** to tune after measurement. "Page" = on-call, "Ticket" = next business day.

| # | Alert | Condition | Severity | Status of signal |
|---|---|---|---|---|
| A1 | API not ready | `/health/ready` ≠ 200 on ≥ 2 consecutive probes (30 s interval) for any instance | Page | EMITTED |
| A2 | Gateway not ready | same, for read or write gateway | Page (write) / Ticket (read) | EMITTED |
| A3 | Production-send flag drift | `productionSends` from write-gateway `/health/ready` differs from the release record | Page (SEV1 candidate) | EMITTED |
| A4 | Worker not processing | oldest ready QUEUED job older than 10 min, **or** no `Job … completed` log line in 15 min while the queue is non-empty | Page | DERIVABLE + logs (worker liveness GAP O-2) |
| A5 | Expired leases not reclaimed | any RUNNING job with `lease_expires_at < now() - 5 min` | Page | DERIVABLE |
| A6 | Dead letters | > 0 new DEAD for `ksef.*` in 15 min; > 10 DEAD of any kind per hour | Page / Ticket | DERIVABLE |
| A7 | Unknown KSeF outcomes | any `SubmittedUnknown` older than 2 h, or > 5 new in 15 min | Page (SEV2) | DERIVABLE |
| A8 | Reconciliation exhausted | any `invoice.reconcile_exhausted` audit row | Page (SEV2) | DERIVABLE |
| A9 | Offline deadline | `OfflineIssued` invoice with deadline ≤ tomorrow and still not accepted | Page | DERIVABLE |
| A10 | Gateway authentication failures | > 5 `Rejected unauthenticated gateway request` per 5 min | Page (possible attack / secret drift) | EMITTED (logs) |
| A11 | API error rate | 5xx > 1 % of requests over 5 min (min 50 requests) | Page | GAP O-1 (count from logs as interim) |
| A12 | API latency | p95 > **500 ms** on list endpoints for 15 min (target from DROP-ONE: p95 list < 500 ms on synthetic 100k under 20 users) | Ticket; Page if > 2 s | **GAP O-1** |
| A13 | Webhook processing stuck | `payment_webhook_events.processed_at IS NULL` and `received_at < now() - 5 min` | Ticket | DERIVABLE |
| A14 | Audit chain broken | scheduled `audit_verify` returns non-NULL for any tenant | Page (SEV1) | GAP O-7 |
| A15 | Connection expiring | KSeF connection `expires_at < now() + 14 days` | Ticket (customer notice) | DERIVABLE |
| A16 | DB storage / connections | storage > 80 %; connections > 80 % of max | Ticket / Page | GAP O-5 |
| A17 | Backup | last successful backup > 26 h; last restore drill > 95 days | Ticket | GAP (platform) |

## 4. Performance targets (from docs/DROP-ONE.md) and how they will be measured
| Target | Measurement today | Production measurement |
|---|---|---|
| 10k neutral records imported < 5 min (local) | `tools/Bench` (benchmark harness; results are reported in BUILD_STATUS.md when run, not here) | job duration log for `import.erp` |
| p95 list < 500 ms on synthetic 100k under 20 users | `tools/Bench` | GAP O-1 (route-level latency histogram) |
| zero lost/duplicate records on tested fault paths | integration tests (`JobsTests`, `GatewayFlowTests`) | A6/A7/A8 alerts |
No KSeF latency or throughput promise is made (DROP-ONE).

## 5. Gap register (observability)
| Id | Gap | Suggested implementation |
|---|---|---|
| O-1 | No metrics or traces exported | OpenTelemetry SDK with ASP.NET Core, HttpClient and Npgsql instrumentation. Export the built-in `Microsoft.AspNetCore.Hosting` and `System.Net.Http` meters, with an attribute allowlist (route template, status, code; never query strings or ids beyond UUIDs). |
| O-2 | Worker has no health or liveness signal | Minimal health listener or heartbeat row. Expose `JobClient.StatsAsync`. |
| O-3 | Readiness ignores blob store, master key and gateways | extend `/health/ready` (without leaking configuration) |
| O-4 | No test asserts that logs contain no payload, NIP or IBAN | log-capturing test over the API and job paths |
| O-5 | No platform monitoring (no IaC) | CloudWatch/RDS alarms in IaC |
| O-6 | No KSeF call timing or status metrics in the gateways | histogram per operation and status class |
| O-7 | No scheduled audit-chain verification | daily worker job per tenant, alert on non-NULL |
| O-8 | Login failures are not logged or counted | log `OnRemoteFailure` code (no identifiers) |
| O-9 | Plain-text console logs, no JSON formatter or correlation id beyond `TraceIdentifier` | JSON console formatter, propagate the W3C trace id to the gateways |
