# ADR 0006: Forward-only, checksummed SQL migrations run by a separate migrator

Status: Accepted (recorded retroactively from code, 2026-12-09)

## Context
The schema carries security controls (RLS policies, grants, `SECURITY DEFINER` functions, immutability triggers). A silently changed or
half-applied migration could weaken isolation without anyone noticing. Runtime processes must not hold DDL rights.

## Decision (as implemented in `src/Infrastructure/Database/MigrationRunner.cs`, `src/Migrator/Program.cs`)
- Plain SQL files `src/Infrastructure/Database/Migrations/NNNN_name.sql`, embedded as resources (`InvoiceOS.Migrations.*`), ordered by
  the numeric prefix.
- Applied by `InvoiceOS.Migrator migrate` as `invoiceos_owner`, under a session advisory lock. Each migration runs in **its own
  transaction** together with its row in `invoiceos_meta.schema_migrations(version, name, sha256, applied_at)`.
- Every run recomputes SHA-256 of every embedded file. A mismatch with the recorded checksum aborts the run before anything new is
  applied ("Write a new migration instead").
- No down migrations. Rollback strategy: backward-compatible (expand/contract) migrations plus application rollback, a roll-forward
  corrective migration, or restore from backup (docs/operations/runbooks.md §3).
- Role bootstrap is a separate command (`bootstrap-roles`) run with an administrative identity. Passwords are passed as
  transaction-local settings and never stored in the SQL file.

## Evidence
`TenantIsolationTests.Migrations_are_recorded_and_rerun_is_a_noop_with_checksums`. Drill
(docs/operations/drills/2026-12-restore-drill.md): rerun after restore = `0 applied, 16 already present`; an intentionally failing
migration left `schema_migrations` and the schema dump hash unchanged; an edited applied migration was refused; in a multi-migration run
the earlier valid migration stayed applied while the failing one rolled back.

## Consequences
- Partial progress is possible at migration granularity. Operators must expect "some applied, one failed" and fix forward.
- Migrations that cannot run in a transaction (e.g. `CREATE INDEX CONCURRENTLY`) are not supported by this runner as written.
- The comment in `MigrationRunner.cs` points to `docs/runbooks/MIGRATIONS.md`, which does not exist. The policy lives in
  `docs/operations/runbooks.md` §3.
