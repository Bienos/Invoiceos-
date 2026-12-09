# ADR 0002: Tenant isolation with PostgreSQL row-level security and restricted runtime roles

Status: Accepted (recorded retroactively from code, 2026-12-09)

## Context
The deployment is pooled (many offices in one database). Application-level filtering alone is one missed `WHERE` away from a
cross-tenant leak. DROP-ONE requires scope-aware keys and FKs, RLS with restricted non-owner roles, FORCE where appropriate, and no
BYPASSRLS at runtime.

## Decision (as implemented)
- Roles (`src/Infrastructure/Database/bootstrap_roles.sql`): `invoiceos_owner` owns all objects (DDL only). Runtime roles `invoiceos_app`,
  `invoiceos_worker`, `invoiceos_gw_read`, `invoiceos_gw_write` and `invoiceos_sim` are `NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB
  NOINHERIT`, with per-role `statement_timeout`/`idle_in_transaction_session_timeout`. `REVOKE CREATE ON SCHEMA public FROM PUBLIC`.
- Context: `app.tenant_id()`, `app.company_ids()`, `app.user_id()`, `app.actor_kind()`, `app.office_scope()` read settings that the
  infrastructure sets **only** with `set_config(…, is_local => true)` at the start of each transaction (`Db.ApplyContextAsync`). A
  pooled connection therefore cannot carry context to the next lease.
- Policies (`0007_security.sql`): every table with `tenant_id` and `company_id` gets `ENABLE` + `FORCE ROW LEVEL SECURITY` and the
  policy `tenant_id = app.tenant_id() AND company_id = ANY(app.company_ids())` for USING and WITH CHECK. Control-plane tables (offices,
  memberships, users, invitations, companies, grants, audit, keys, subscriptions) have specific policies. The owner gets explicit
  `TO invoiceos_owner` policies only where `SECURITY DEFINER` functions need them.
- Composite keys and FKs `(tenant_id, company_id, …)` everywhere, so a row cannot reference another tenant's parent.
- Deny-by-default grants: no DELETE on business tables. Append-only tables get INSERT+SELECT only. `connection_secrets`,
  `audit_heads` and `job_fairness` have no runtime privileges.
- Cross-tenant operations (job claim, identity resolution, office creation, gateway credential access) only through `SECURITY DEFINER`
  functions with `SET search_path = pg_catalog, app`.
- Office context (role, grants, kill switches) is re-derived from the DB per request (`app.principal_context`), never from client input.

## Evidence
`tests/IntegrationTests/Database/TenantIsolationTests.cs` (roles not superuser/BYPASSRLS, all tenant tables forced, cross-tenant
read/write blocked, ungranted company invisible, no context = no rows, no leak across pooled transactions). Restore drill
(docs/operations/drills/2026-12-restore-drill.md): RLS state and 0-row behaviour survive `pg_dump`/`pg_restore`.

## Consequences
- RLS limits the blast radius of query bugs. It does **not** protect against a compromised runtime process, which can set any context
  (stated in `0007_security.sql`). Do not market pooled RLS as such a protection (DROP-ONE).
- Backups must be taken by a superuser/BYPASSRLS identity. The owner role cannot dump FORCE-RLS tables (drill).
- Seven tables are RLS-enabled but not forced (jobs, job_fairness, job_kind_limits, outage_declarations, payment_webhook_events,
  telemetry_daily, dataprotection_keys). Their owner-level access is used by operators and `SECURITY DEFINER` functions.
