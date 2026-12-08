# 08 — V4.1 independent review, decisions and release evidence

Reviewed 2026-12-08. V4 is a coherent specification, not an implemented service. This addendum refines existing decisions; unresolved assumptions require owner approval. Do not treat it as a certification.

## Findings and disposition
| Severity / priority | Observed gap in V4 | Required resolution |
|---|---|---|
| High | Local hook is a pattern detector, not process isolation; hosted settings and branch publication differ | External platform boundary and protected repository; see 09; direct-write guard improved but still not a sandbox |
| High | Shared runtime can access multiple tenants; RLS context is mutable | Explicit blast-radius acceptance, segregated gateway and identities; test cross-scope paths, evaluate isolated pilot |
| High | Optima actual export and posted/buffer semantics unverified | Feasibility gate before integration investment |
| High | Fixture MATCHED_EXACT can be read as complete accounting validation | Separate match, comparison, posting, coverage and review statuses |
| High | Starter test success does not prove finance or security correctness | Independent integration/adversarial tests and release evidence |
| Medium | Full AWS reference design may be expensive for early validation | Synthetic local stage, isolated pilot, cost ADR before provisioning |
| Medium | Phase 3+ rule-engine wording contradicted Phase 4 in delivery | Aligned to Phase 4+ |
| Medium | Product pricing and savings unverified | Paid pilot, time study, false-positive cost and support measurement |

## Phase -1 — three decisive feasibility checks
1. ERP: obtain authorized synthetic export or vendor-provided sample and licence/version documentation. Prove unique document identity, KSeF reference where available, currency/gross, correction handling, period, buffer vs posted status and export completeness. If any missing, narrow claims or choose a different ERP. Never assume a neutral CSV proves commercial connector feasibility.
2. KSeF: pin official API, SDK and XSD; determine read-only authorization for the company and allowed subject scope. Verify HWM/export pagination, rate limits, test environment and permission revocation in separate TEST runner. No production secrets or records in coding cloud.
3. Buyer: 5 workflow walkthroughs and 3 paid design-partner commitments as target, not claimed results. Compare existing tools' month-end controls, estimate false-positive handling time and total cost. Agree precise job-to-be-done before broader product development.
Synthetic prototype may proceed while evidence is gathered, but missing checks block real integration or paid pilot infrastructure.

## First usable product: one month-end report
Office -> company -> select period and source scope -> import KSeF and ERP snapshots -> verify coverage -> list evidence-based discrepancies -> accountant reviews -> export summary. No writes outside application. No dashboard KPI that treats incomplete coverage as healthy. Show separate incoming/outgoing direction, posting state, matching result and last successful refresh. One ERP, one repeatable workflow. No AI, banking or billing in first vertical slice.

## Acceptance matrix (not executed tests)
| ID | Input/scenario | Expected observable result |
|---|---|---|
| A01 | Two offices; same company NIP or invoice ref | No cross-office match, access, export or deduplication |
| A02 | Two companies in one office; restricted accountant | API, SQL, file links, jobs and report deny unauthorized company |
| A03 | Revocation during job | No new external operation or persistence under revoked grant; document in-flight exception and alert |
| A04 | Same reference/gross, ERP status buffer | Identity/amount agreement; not claimed posted |
| A05 | Complete KSeF, incomplete ERP | Coverage incomplete; no confident missing-in-ERP claim |
| A06 | Complete ERP, partial KSeF, foreign/out-of-scope document | Not a tax violation; coverage and exclusion explicit |
| A07 | One reference, two ERP candidates | Duplicate/ambiguous; never confirm exact single match |
| A08 | Null vs zero; distinct currency; negative correction | Preserve original values and report correct distinct outcomes |
| A09 | Upload replay / same idempotency key different digest | No duplicate observations from same replay; conflicting request rejected |
| A10 | Crash before object finalize/DB commit/cursor commit; expired worker | Reprocess safely, no lost records, no cursor advancement prematurely |
| A11 | KSeF HWM boundary ties, truncation, partial result, 429 | Correct pinned-spec continuation, deduplication, bounded retry/fairness |
| A12 | Hostile XML/ZIP/CSV, stale link, wrong scope | No external entity resolution, bounded parsing, no cross-scope download |
| A13 | Source changes after review | New immutable observation; previous evidence remains; reopen if material |
| A14 | Restore backup following lawful deletion | Reapply deletion manifest, verify access and cursor; never resurrect access silently |
| A15 | Production build with fake auth or test adapter | Fail startup; no invoice issuance or ERP mutation route in MVP |
| A16 | Full report for 100k synthetic records | Measure indexed queries, bounded memory, p95 and queue age; no silent truncation |

## Data model refinement
Represent evidence as source snapshots, per-source coverage (scope, period, cutoff, filters, subject, rejected counts, status), immutable observations, links and stable issue records. Preserve source values; compute comparisons as separately versioned derived fields. A review reason changes local review status only. Document denominator and unsupported cases. Reconciliation results do not prove tax compliance. Never substitute AI for source data.

## Release record
For each vertical slice store commit, acceptance IDs, exact commands and logs without sensitive payload, tested runtime and dependency versions, known limitations, risk owner, rollback and human reviewer. CI must actually execute integration tests using real PostgreSQL roles; unit tests or synthetic screenshot do not count as production assurance. Block pilot until security/legal/accounting approvals, actual TEST integration, restore drill and measured usability. Existing starter tests cover only bootstrap policy behavior.

## Budget
Use previous 599 PLN/mo price hypothesis. At 75% target gross margin the COGS ceiling is 149.75 PLN per office/month including allocated infrastructure, support, licences, backup. At 5 offices that is 748.75 PLN total, potentially below the cost of a full production stack; pilot may deliberately run at lower margin with explicit budget. Measure actual service cost; do not lower security to hit target. No unverified cloud cost estimate.

## Source checks for this review
- https://code.claude.com/docs/en/claude-code-on-the-web — hosted network, GitHub workflow, repository bundles, settings limitations.
- https://code.claude.com/docs/en/settings — precedence and managed settings.
- https://github.com/CIRFMF/ksef-api/blob/main/pobieranie-faktur/przyrostowe-pobieranie-faktur.md — official HWM synchronization guidance; pin before implementation.
- https://www.postgresql.org/docs/current/ddl-rowsecurity.html — RLS owner/BYPASSRLS caveats.
