# Drop One acceptance and release evidence
For each requirement in DROP-ONE.md track implementation, exact test command/results, screenshots or reproducible workflow, unavailable dependencies and unresolved risk. Implement tests before or alongside code. All tests are development tasks, not separate PoCs. Continue automatically after successful checks; if a check fails, fix or report blocker and work on unrelated tasks.

| Area | Required verification |
|---|---|
| Build | clean restore with locks, .NET build/test, TS lint/typecheck/test/build; no fabricated green results |
| Local app | reproducible Compose startup, migrations, synthetic seed, end-to-end UI; production fails closed with demo adapter/auth |
| Auth | MFA via provider, session/CSRF, authorization, revoked memberships, tenant cross-access API/DB/jobs/storage/exports/cache |
| XML/CSV | schema version, malformed inputs, XXE, ZIP bomb, huge streaming, formula injection, missing vs zero, decimal/rounding, corrections |
| Sync | HWM/export truncation/replay, partial package, crash before checkpoint, expired/revoked creds, 429/5xx and fairness |
| Guard | identical records, mismatch, duplicate, ambiguous, incomplete coverage, outside KSeF, exact repeatability, no silent edits |
| Bank | partial/multiple matches, refunds, currency and ambiguity, no payment initiation |
| Rules | tenant scope, version/approval, conflict, simulation, no guessed accounts/tax, regression diff and rollback |
| ERP | valid import/export manifest, unsupported connector fails honestly, external posting confirmation required, no direct database writes |
| Billing | unique numbering, recurring idempotency, schema/totals, stale approval, partial batch, unknown timeout, no blind resubmit, UPO, correction, verified offline deadlines |
| AI | no-model mode, valid/invalid suggestions, injection, abstention, no write privileges, source preservation, no cross-tenant learning |
| Subscription | sandbox signed webhook, duplicate event, entitlement checks, no card storage |
| Operations | no secrets/payload in logs, restore/rollback drill, health and alerting, measured latency/throughput/cost, vulnerability scans |
| UX | accessible keyboard navigation, Polish labels, real data-backed screen, status/error/coverage visibility, full demo journey |

## Release conditions (not development pauses)
Actual authorized KSeF TEST results, vendor ERP verification, independent security review/pentest, accounting/tax/legal/RODO review, verified backup restore, resolved critical/high risk findings or formally accepted time-bound exceptions, release approvals and customer grants. Protected CI with no prod secrets on PR, separate deploy identity, immutable artifacts, reviewed migrations. No actual production release until satisfied. Human approval is required for real writes, provisioning and rollout; not for each code task. Verify current official sources before activating any legal rule, provider API or offline billing mode. Historical and synthetic agreement does not prove legal correctness.
