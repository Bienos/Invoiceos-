# ADR 0004: Transactional outbox in PostgreSQL with fenced job leases

Status: Accepted (recorded retroactively from code, 2026-12-09)

## Context
Business state changes (import accepted, invoice approved for sending, export requested) must reliably trigger asynchronous work. That
work must not run twice concurrently, must stop on revocation or kill switch, and must not be persisted by a worker that has lost
ownership. DROP-ONE rules out Kafka/Kubernetes unless measurement justifies them, and forbids claiming exactly-once across external
systems.

## Decision (as implemented)
- `app.jobs` **is** the outbox (`0001_foundation.sql`). Jobs are inserted in the same transaction as the business change
  (`JobQueue.EnqueueAsync`). They are idempotent per `(tenant_id, kind, idempotency_key)` with `ON CONFLICT DO NOTHING`.
- Claim: `app.claim_jobs` (`SECURITY DEFINER`, `0007_security.sql`) requeues expired leases (or dead-letters them), picks ready jobs with
  per-company fairness (`app.job_fairness`) and per-kind concurrency limits (`app.job_kind_limits`), skips killed or archived
  offices/companies, and locks with `FOR UPDATE SKIP LOCKED`. Each claim increments `fencing_token` and sets
  `lease_expires_at` (per-kind lease seconds).
- Heartbeat: `app.job_heartbeat` extends the lease only if the token matches. If it does not match, `JobRunner` cancels the handler.
- Fence: every tenant transaction a handler opens first calls `app.job_assert_fence(id, token)`. It locks the job row until commit and
  re-checks token, status, lease, office/company kill switch, connection status, revocation epoch, expiry and the requester's
  membership and grant.
- Completion/failure: `app.job_complete` / `app.job_fail` (token-checked; backoff; `DEAD` after `max_attempts`); `app.job_defer` for
  polling without consuming attempts (bounded at 1000 deferrals).
- External side effects (KSeF sends) are not fenceable. They use a durable attempt row written before the call, a unique "one open
  attempt" index, a gateway-side re-check (`app.gateway_check_submission`) and reconciliation on unknown outcomes (see
  `SubmissionProcessor.cs`). Exactly-once is **not** claimed.

## Evidence
`tests/IntegrationTests/Database/JobsTests.cs` (idempotent enqueue in the business transaction, stale worker rejected after lease expiry,
backoff and dead-letter, fairness and kind limits, kill switch/requester revocation/connection epoch stop jobs, cross-tenant fence
mismatch); `GatewayFlowTests` (lost response, lost request, duplicate delivery).

## Consequences
- No broker to operate. Throughput is bounded by PostgreSQL (claim window of 5000 ready jobs per round).
- Finished jobs are never deleted (privacy R-5 / ops OPS-6).
- Job state is visible to operators by SQL (`app.job_stats()`), but it is not yet exported as metrics.
