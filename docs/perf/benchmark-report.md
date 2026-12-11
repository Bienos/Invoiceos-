# Benchmark report: Drop One (synthetic data, local hardware)

Measured 2026-12-09 at commit `de77fb6` with `tools/Bench`. Raw output: `docs/perf/raw/benchmark-20261209-0249.{md,json}`.
The harness creates a fresh database, starts the Release API and worker as separate processes and drives everything through the
public HTTP API (cookie session, CSRF), exactly as the web app does. It uses synthetic DEMO data only. A run with any failed request
is marked INVALID and exits with code 2. This run had 0 errors.

## Environment
4 vCPU Intel Xeon @ 2.30 GHz, 16 GB RAM, Ubuntu 24.04, .NET 10.0.15, PostgreSQL 17.12 in Docker on the same machine (default
configuration). API, worker, PostgreSQL and the load generator share the 4 vCPUs, so absolute numbers are conservative for a deployment
where the database runs on its own host. These numbers are **not** a statement about KSeF latency or throughput: no MF system is involved.

```
dotnet run -c Release --project tools/Bench -- --admin "<postgres admin connection string>" \
  --api <published api>/InvoiceOS.Api.dll --worker <published worker>/InvoiceOS.Worker.dll \
  --erp-sizes 1000,10000,100000 --docs 100000 --sessions 20 --duration 60 --warmup 10 --out <dir>
```

## Targets (docs/DROP-ONE.md) and results

| Target | Result | Met |
|---|---|---|
| 10 000 neutral records imported in < 5 min (local) | 10 000-row ERP neutral import: **3.4 s** (upload → COMPLETED) | yes |
| p95 list latency < 500 ms at synthetic 100k under 20 users | 311 000 documents, 200 000 findings, 20 concurrent users: p95 **73 ms** overall, worst endpoint p95 **109 ms** | yes |
| Report p50/p95, throughput, memory, cost assumptions | tables below; cost in `docs/perf/cost-model.md` | yes |
| Zero lost/duplicate records in tested fault paths | every import accepted exactly the generated count, 0 rejected; fault paths are covered by integration tests (rollback on mid-file failure, lost responses, duplicate deliveries), not by this benchmark | yes (scope as stated) |

## Imports (upload → terminal status)

| Import | Records | Seconds | Records/s | Worker peak RSS | Worker CPU s |
|---|---:|---:|---:|---:|---:|
| ERP neutral 1 000 | 1 000 | 1.4 | 735 | 95 MB | 0.3 |
| ERP neutral 10 000 | 10 000 | 3.4 | 2 950 | 166 MB | 1.5 |
| ERP neutral 100 000 | 100 000 | 14.0 | 7 163 | 364 MB | 1.6 |
| FA(3) XML ZIP, 10 000 documents (×10) | 100 000 | 13.3 to 40.0 each, median 18.0 | median 556 | ≤ 461 MB | 8.3 to 10.8 each |

Small imports are dominated by fixed job latency (queue poll, transaction, snapshot bookkeeping), so records per second grows with size.
The FA(3) path parses and validates each XML against the hardened parser, stores the original encrypted, and normalizes it. It costs
about 1 ms of worker CPU per document. The second ZIP took 40 s in this run and 37 s in the previous one, while the others took 13 to 18 s.
The cause was not investigated. It is probably autovacuum/autoanalyze of the freshly loaded `documents` table. It is recorded as observed.

## Reconciliation

100 000 KSeF-side (manual XML) documents against 100 000 ERP documents for one company and period:
**200 000 findings in 34.4 s**, worker peak RSS **1 344 MB**, worker CPU 13.0 s, completed on the first attempt.

Defects found by this benchmark and fixed before this run:

| Run | Result | Cause | Fix |
|---|---|---|---|
| before migration 0017 | search p50 1.9 s, queue p95 4.9 s | RLS blocked index use (non-leakproof operators) | 0017 leakproof prefix search + queue indexes |
| 02:17 (`raw/…-before-stats-fix.md`) | 268.8 s, first attempt failed `DB_UNAVAILABLE` | 30 s Npgsql client timeout (server limit 300 s) **and** quadratic foreign-key checks | worker client timeout follows the role (330 s); `ANALYZE app.findings` inside large merges (0020) |
| 02:49 (this report) | 34.4 s, first attempt | — | — |

The quadratic behaviour was reproduced in isolation (fresh migrated database, 5 000-row chunks: 1.6 s rising to 10.5 s per chunk;
after the fix about 0.6 s per chunk). Explanation: with no statistics for the company, PostgreSQL served each foreign-key check from
`finding_events` and `finding_document_links` with an index on `(tenant_id, company_id, …)` filtered on `id`, so every check scanned the
company's findings.

Memory: reconciliation keeps both sides of the period in memory. The peak was 1.34 GB here and 1.79 GB in the earlier run, which
included a failed attempt.

**Re-measured 2026-12-11** (same machine type, same commands; raw output `raw/benchmark-20261211-0851.*`), after the worker started
keeping only the header fields reconciliation reads (`ReconProjection`, proven equivalent by `ReconProjectionTests`). Both workers were
run back to back against identical synthetic data:

| Worker | Findings | Reconciliation time | Worker peak RSS |
|---|---:|---:|---:|
| before (commit 13f4398, full documents) | 200 000 | 38.0 s | 1 342 MB |
| after (slim documents) | 200 000 | 34.0 s | 974 MB |

A 27 % lower peak. The rest is mostly the 200 000 findings with their evidence and the merge against existing findings, which still
happen in memory. The Fargate worker stays at 4 GB. A streaming reconciliation is not implemented, which limits a single company-period
to a few hundred thousand documents per worker task.

The benchmark tool now resets the synthetic office's monthly usage counter before each import: since the monthly document allowance,
311 000 documents in one office exceed every plan's hard cap (PRO: 108 000) and imports were correctly refused with
`PLAN_DOCUMENT_LIMIT`. Latency in these runs (p95 113–116 ms, same API build in both) is higher than the 2026-12-09 figures below
because of the machine's state that day; it was not investigated and is not attributed to this change.

## List latency: 20 concurrent users, 60 s after a 10 s warm-up

20 distinct invited users (role Accountant), each with its own cookie session, on one office with 311 000 documents and 200 000 findings.
**9 204 requests, 153 req/s, 0 errors.** API peak RSS 222 MB.

| Request | Count | p50 ms | p95 ms | p99 ms | max ms |
|---|---:|---:|---:|---:|---:|
| documents, first page | 1 050 | 19.9 | 38.3 | 49.9 | 66.1 |
| documents, deep page (cursor paging) | 3 854 | 19.1 | 37.7 | 48.2 | 71.1 |
| documents, filtered (direction + date range) | 1 102 | 32.5 | 63.8 | 82.9 | 119.9 |
| documents, prefix search | 1 055 | 7.6 | 16.0 | 22.6 | 25.8 |
| findings queue (severity order) | 1 049 | 7.5 | 16.5 | 22.1 | 36.7 |
| Today dashboard | 1 094 | 68.1 | 109.1 | 140.8 | 165.2 |
| **all** | 9 204 | 19.2 | 73.3 | 102.4 | 165.2 |

Throughput is bounded by the load generator and shared CPUs, not by a measured saturation point. No capacity limit is claimed beyond
these numbers.

## Not measured
- Performance on RDS/Fargate (network latency between API and database, gp3 IOPS). Re-run on the target platform before launch
  (release checklist D5).
- Mixed write/read load (imports during interactive use). The phases above ran one after another.
- KSeF sync and send throughput: these depend on MF limits and are not benchmarked against MF.
- Browser rendering time of the SPA.
