# 06 — Implementation phases and release controls

## Phase -1 — feasibility and buyer evidence
See docs/08-review-and-acceptance.md. Obtain a vendor-supported ERP sample contract, read-only KSeF capability evidence and buyer workflow evidence in parallel. Synthetic development may proceed with explicit assumptions, but no real connector or paid infrastructure until its gate.

## Phase 0 — foundation
Human confirms private repo, agent boundary and product scope. Claude creates solution and frontend, supported pinned versions, formatter/analyzers, unit and integration test setup, CI commands, synthetic demo and ADRs. Dev identity only; no deploy. Gate: clean build/test on fresh checkout, review dependency licence and lockfiles, no placeholders presented as working, startup mock only. Record versions and official docs commits.

## Phase 1 — Guard vertical slice
Domain records, money, import, normalization, real PostgreSQL scope/migrations, auth integration with dev test issuer, reconciliation algorithm and UI evidence, jobs and audit. Test one synthetic workflow end-to-end and negative access matrix. Gate: deterministic outputs, supported fixture coverage, import failure/retry, exact source retention, no external connections, no ability to send invoice. Mock auth only isolated integration/dev; production boot must refuse it.

## Phase 2 — read-only KSeF + first ERP
Verify MF SDK/openapi/XSD, scope, test environment, permission workflow, official HWM semantics, rate limits and error cases. Build read-only adapter and test against fake plus manually authorized TEST runner. Optima neutral export prototype first, obtain vendor-supported real sample format, licensing and posting status semantics, then adapter. No direct ERP DB write. Gate: test evidence of pagination/truncation/duplicate handling, package integrity, token revoke, lost response, rate-limit fairness, scope and coverage. A test failure cannot be hidden behind mock fallback. Document API version and known unsupported cases.

## Phase 3 — controlled pilot
Implement cloud IaC in separate reviewed PR, security scanning, independent pentest and fix, legal/accounting DPA and scope sign-off, restore exercise, trial in segregated approved environment, read-only client consent/authorization, manual verification. Claude no data access. Production capability stays read-only. Compare competitor demo, pilot metrics, pricing. Gate: paid value proven and independent reviewers accept risks. No automatic posting.

## Phase 4 — Automate / Billing (new design approvals)
Rule replay and recommendations first; add ERP review buffer only after supported API and explicit approval. Separate billing service/credential scope, immutable approvals, idempotency, batch statuses/UPO, corrections, offline modes and legal deadlines based on fresh official sources. Separate threat model and tax/accounting review. External AI only after evaluation and contractual privacy review. Separate product/technical go/no-go for each.

## Required test matrix
| Suite | Coverage |
|---|---|
| Unit | money, normalization, matching, state transitions, rule conflicts, idempotency |
| Integration real DB | RLS with runtime role, connection reuse, constraints, transaction races, outbox leases, replay, migrations |
| Contract | official KSeF SDK pinned contracts, FA(3) schema, ERP fixtures, API OpenAPI/DTO changes |
| E2E | auth, two tenants/two companies, import, review, export, denied access, stale coverage, revocation |
| Security | OWASP ASVS 5.0 level 2 baseline, targeted higher controls; BOLA/IDOR, CSRF, XSS, SSRF, XXE, CSV/ZIP, audit leakage, dependency and secret scans |
| Fault injection | crashes between storage/DB/checkpoint, timeouts, 429, partial results, lease expiry, corrupted file, expired credential |
| Performance | reproducible synthetic load, peak fairness, queue age, memory, p95, DB query plans, spend |
| Recovery | backup restore, reconciliation and offboarding, incident tabletop |

## CI and release
Initial starter CI checks only bootstrap; add .NET restore locked-mode/build warnings-as-errors/test, TS lock install/lint/typecheck/test/build, real PostgreSQL integration, Playwright, dependency/licence/secret scans, SAST, image/IaC scans, SBOM/provenance. Pin reviewed action commits (starter workflow uses immutable action SHA); verify actual tool versions. CI should fail on test error, critical/high vulnerabilities unless documented approved time-bound exception, missing test report, secret finding or contract change without approval. Use separate jobs/identities; untrusted PR cannot access secrets or deploy; no pull_request_target with untrusted checkout. Branch protection required checks + human reviews, no force push; protect `.claude`, `.github`, `infra`, security and domain controls with CODEOWNERS mapping to real team; require review and no self-approval. Apply IaC/deploy only via separate protected environment approval; no production credential in build job. Build once, promote immutable signed artifact, rollback compatible versions. Keep migrations explicit and reviewed; never destructive migration automatically. Do not add a blanket bypass for demo.

## Definition of done
Acceptance test evidence, exact commands and pass/fail, review of security/data boundaries, scoped logging, migration/rollback, docs/ADR, limitations, no invented API or tax rule, no untested release claims. Human approvals: product owner (scope), lead engineer (design), security specialist (risk), accountant/tax counsel (domain), privacy/legal (DPA/retention), operations owner (restore/incident). A single person may own multiple roles during exploration, but independent reviews required for financial/security release. Claude reviewers are useful but not independent human sign-off.
