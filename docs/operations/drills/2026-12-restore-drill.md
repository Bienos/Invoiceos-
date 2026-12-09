# Drill record: backup/restore and migration failure (2026-12-09)

**Result: PASS on every database-level check listed below.**
Scope limits: local throwaway container with synthetic data only. Blob storage and the master key were **not** part of this drill (see §7).

| Item | Value |
|---|---|
| Date (UTC) | 2026-12-09, container started 01:59:49Z, removed 02:02:56Z |
| Operator | coding agent (automated session), commands executed as shown |
| PostgreSQL | `postgres:17-alpine@sha256:cc4e2396139bef278ab10859a6c70354cdf388d845381a01ca0aadce12f104c0` (same pin as `infra/local/compose.yaml`), `postgres (PostgreSQL) 17.12` |
| Container | `ios-drill-55466`, `--cpus 1`, `127.0.0.1:55466`, removed at the end (`docker rm -f`) |
| Code | this repository at the commit that adds this record (16 migrations, `0001`–`0016`) |
| Toolchain | .NET SDK 10.0.404 (`/root/.dotnet`), `InvoiceOS.Migrator` built `-c Release` |
| Data | synthetic only: 2 offices, 2 users (`@example.test`), 2 companies (NIP prefix `99`), 400 documents, 40 audit events + 2 `office.created`, 1 job |
| Credentials | synthetic, drill-only (`synthetic-drill-*`), never reused |
| Scripts | `docs/operations/drills/2026-12-restore-drill-scripts/*.sql` (copied verbatim from the drill workspace) |

## 1. Start the database, bootstrap roles, migrate

```bash
docker run -d --name ios-drill-55466 --cpus 1 -e POSTGRES_DB=invoiceos -e POSTGRES_USER=invoiceos_bootstrap \
  -e POSTGRES_PASSWORD=synthetic-local-only -p 127.0.0.1:55466:5432 \
  postgres:17-alpine@sha256:cc4e2396139bef278ab10859a6c70354cdf388d845381a01ca0aadce12f104c0
export PATH=/root/.dotnet:$PATH
dotnet build src/Migrator/InvoiceOS.Migrator.csproj -c Release            # 0 Error(s), 6.19 s
export Bootstrap__AdminConnectionString="Host=127.0.0.1;Port=55466;Database=invoiceos;Username=invoiceos_bootstrap;Password=synthetic-local-only;Gss Encryption Mode=Disable"
export Bootstrap__Passwords__Owner=synthetic-drill-owner-0001 Bootstrap__Passwords__App=synthetic-drill-app-00001 \
       Bootstrap__Passwords__Worker=synthetic-drill-worker-001 Bootstrap__Passwords__GatewayRead=synthetic-drill-gwread-01 \
       Bootstrap__Passwords__GatewayWrite=synthetic-drill-gwwrite-1 Bootstrap__Passwords__Simulator=synthetic-drill-sim-00001
dotnet run --no-build -c Release --project src/Migrator -- bootstrap-roles
export Database__Owner="Host=127.0.0.1;Port=55466;Database=invoiceos;Username=invoiceos_owner;Password=synthetic-drill-owner-0001;Gss Encryption Mode=Disable"
dotnet run --no-build -c Release --project src/Migrator -- migrate
```
Output:
```
Roles bootstrapped: invoiceos_owner, invoiceos_app, invoiceos_worker, invoiceos_gw_read, invoiceos_gw_write, invoiceos_sim.   (real 0.906 s)
applied  0001_foundation.sql sha256=72fbca7e4c19
applied  0002_connect.sql sha256=19400b1f0eaf
...
applied  0016_finding_document_links.sql sha256=680ccbaa9288
Migrations: 16 applied, 0 already present.                                                                                    (real 1.357 s)
```

## 2. Synthetic dataset through the runtime role
`seed.sql` runs as **`invoiceos_app`**: `app.upsert_user` and `app.create_office` (`SECURITY DEFINER`), then one transaction per tenant
with transaction-local context (`set_config(..., true)`, the mechanism of `Db.ApplyContextAsync`): company, settings, grant, snapshot,
documents (250 for tenant A, 150 for tenant B), audit events through `app.audit(...)` (25 / 15), and one job.
The `wrapped_key` passed to `create_office` is 32 random bytes. This drill does not decrypt objects.
```bash
docker cp seed.sql ios-drill-55466:/tmp/seed.sql
docker exec -e PGPASSWORD=synthetic-drill-app-00001 ios-drill-55466 psql -h 127.0.0.1 -U invoiceos_app -d invoiceos -v ON_ERROR_STOP=1 -f /tmp/seed.sql
# INSERT 0 250 … audit_a 25 … COMMIT … INSERT 0 150 … audit_b 15 … COMMIT     (real 0.142 s)
```

## 3. Baseline verification (before backup)
`verify_admin.sql` (bootstrap superuser) and `verify_app.sql` (`invoiceos_app`); outputs saved as `before_*.txt`.

Non-empty tables (exact counts):
```
 app.audit_heads 2 | app.audit_log 42 | app.companies 2 | app.company_grants 2 | app.company_settings 2 | app.documents 400
 app.job_kind_limits 14 | app.jobs 1 | app.memberships 2 | app.offices 2 | app.onboarding_steps 2 | app.source_snapshots 2
 app.subscriptions 2 | app.telemetry_daily 1 | app.tenant_keys 2 | app.users 2 | invoiceos_meta.schema_migrations 16
 tables_total 65 | rows_total 496 | counts_fingerprint 32534af4e603f7e2c2e05ad0b7f3ae28
 documents_fingerprint 97135d048e27ad8b4e88db38571dd0c8
 audit head tenant …000a: rows 26, last_seq 26, f325f72e5aadcf2f89686b9bf0cc90a5c5f6b7c9c3ef50c196279f3263505c00
 audit head tenant …000b: rows 16, last_seq 16, b83b5d96f5c050c2f8b91c1a8a27ae04fbfaae1b817a441b387174cc69c83583
 roles: invoiceos_app/owner/worker/gw_read/gw_write/sim rolsuper=f rolbypassrls=f (invoiceos_bootstrap = container superuser)
 app tables: 56, RLS enabled 56, RLS forced 49; policies in app/gw/sim: 85
```
RLS (as `invoiceos_app`):
```
 no_context      documents 0 | companies 0 | audit_log 0 | offices 0 | jobs 0
 tenant_a        documents 250 | audit_log 26 | audit_verify(A) = NULL (intact) | tenant_b_docs_visible 0
 tenant_b        documents 150 | audit_log 16 | audit_verify(B) = NULL (intact)
 spoofed_company (tenant A context, tenant B company id) documents 0
```

## 4. Backup, drop, restore
```bash
time docker exec ios-drill-55466 pg_dump -U invoiceos_bootstrap -d invoiceos -Fc -f /tmp/invoiceos-drill.dump      # real 0.366 s
#   355159 bytes, sha256 90b87130e39fef1789496cecc19a6a45e09acfd2b0c086e80ad05c4bcda53161
#   archive TOC: 65 TABLE DATA, 85 POLICY, 64 ROW SECURITY entries
time docker exec ios-drill-55466 psql -U invoiceos_bootstrap -d postgres -v ON_ERROR_STOP=1 -c "DROP DATABASE invoiceos WITH (FORCE)"   # real 2.244 s
docker exec ios-drill-55466 psql -U invoiceos_bootstrap -d postgres -Atc "select count(*) from pg_database where datname='invoiceos'"     # 0
time docker exec ios-drill-55466 pg_restore -U invoiceos_bootstrap --create --exit-on-error -d postgres /tmp/invoiceos-drill.dump      # real 0.518 s, exit 0
```

### 4.1 Post-restore verification
```bash
docker exec ios-drill-55466 psql -U invoiceos_bootstrap -d invoiceos -v ON_ERROR_STOP=1 -f /tmp/verify_admin.sql > after_admin.txt
docker exec -e PGPASSWORD=… ios-drill-55466 psql -h 127.0.0.1 -U invoiceos_app -d invoiceos -v ON_ERROR_STOP=1 -f /tmp/verify_app.sql > after_app.txt
diff before_admin.txt after_admin.txt && echo ADMIN_IDENTICAL     # ADMIN_IDENTICAL
diff before_app.txt  after_app.txt  && echo APP_IDENTICAL         # APP_IDENTICAL
```
| Check | Before | After | Result |
|---|---|---|---|
| Row counts (65 tables, 496 rows), counts fingerprint | `32534af4…` | `32534af4…` | identical |
| Documents content fingerprint | `97135d04…` | `97135d04…` | identical |
| Audit heads (seq + hash) both tenants | as §3 | as §3 | identical |
| `audit_verify` tenant A / B | NULL / NULL | NULL / NULL | chain intact |
| No-context reads as `invoiceos_app` | 0 rows | 0 rows | RLS enforced |
| Spoofed company id | 0 | 0 | RLS enforced |
| RLS enabled/forced, policies | 56/49, 85 | 56/49, 85 | identical |
| `schema_migrations` versions + sha256 | 16 rows | 16 rows | identical |
| Database ACL | — | `{invoiceos_bootstrap=CTc, invoiceos_owner=Cc, invoiceos_app=c, invoiceos_worker=c, invoiceos_gw_read=c, invoiceos_gw_write=c, invoiceos_sim=c}` | restored by `--create` |

Additional post-restore checks (`post_restore_app.sql` as `invoiceos_app`, plus one as `invoiceos_owner`):
```
app.audit('drill.post_restore', …)   → last_seq_after_append 27, audit_verify(A) = NULL   (chain continues from the restored head)
UPDATE app.documents … (invoiceos_app)        → ERROR: permission denied for table documents
UPDATE app.audit_log … (invoiceos_app)        → ERROR: permission denied for table audit_log
UPDATE app.documents … (invoiceos_owner, with tenant context) → ERROR: documents are immutable (only legal_hold may change)
UPDATE app.documents … (invoiceos_owner, no context)          → UPDATE 0 (FORCE RLS applies to the owner)
```

### 4.2 Migration rerun after restore (checksum no-op)
```
dotnet run --no-build -c Release --project src/Migrator -- migrate
present  0001_foundation.sql sha256=72fbca7e4c19
… (all 16 "present")
Migrations: 0 applied, 16 already present.          (real 0.898 s, exit 0)
schema_migrations: 16 rows, max(applied_at) 2026-12-09 02:00:16.364571+00 (unchanged = original apply time)
```

### 4.3 Backup identity finding (important for runbooks)
```
pg_dump as invoiceos_owner (default):
  pg_dump: error: query failed: ERROR:  query would be affected by row-level security policy for table "ai_suggestions"
pg_dump as invoiceos_owner --enable-row-security --data-only -t app.documents | grep -c DRILL-A-   → 0   (silently empty!)
pg_dump as invoiceos_bootstrap (superuser)  --data-only -t app.documents | grep -c DRILL-A-        → 250
```
Conclusion: backups must run as a superuser/BYPASSRLS identity. `--enable-row-security` must never be used for backups
(docs/operations/runbooks.md §2.1).

## 5. Migration-failure drill (scratch copy, nothing committed)
A scratch copy of `Directory.*.props`, `NuGet.config`, `global.json` and `src/{Domain,Application,KsefContracts,Infrastructure,Migrator}`
was made **outside the repository** (agent scratchpad), and the migrator was rebuilt there. State was captured with `schema_state.sql`
plus a hash of `pg_dump --schema-only` (with the `-- Dumped`/`\restrict` lines filtered out).

Baseline:
```
 migrations 16 | max_version 0016 | migrations_fingerprint 90e51ed6d87c639956090c32239a4e87 | app_relations 176 | drill_table (null) | drill_column 0 | job_kind_limits 14
 schema-only dump sha256 e46291a5c9b44029031e8825128863107825709d2c75c8ac392dc078cace869e
```

### 5.1 Failing migration rolls back atomically
Scratch file `0017_drill_intentional_failure.sql`:
```sql
CREATE TABLE app.drill_should_not_exist (id integer PRIMARY KEY);
ALTER TABLE app.companies ADD COLUMN drill_should_not_exist integer;
INSERT INTO app.job_kind_limits (kind, max_per_company, lease_seconds) VALUES ('drill.kind', 1, 60);
DO $$ BEGIN RAISE EXCEPTION 'DRILL_INTENTIONAL_FAILURE'; END $$;
```
```
migrate failed: PostgresException: P0001: DRILL_INTENTIONAL_FAILURE      (exit 1, real 0.829 s)
after: migrations 16 | 0016 | 90e51ed6d87c639956090c32239a4e87 | 176 | (null) | 0 | 14     → identical (diff empty)
schema-only dump sha256 e46291a5…869e                                                     → identical  ("UNCHANGED")
advisory locks held afterwards: 0
```

### 5.2 Edited applied migration is refused
Scratch edit: append `-- drill: edited after being applied` to `0016_finding_document_links.sql` (with 0017 removed):
```
migrate failed: InvalidOperationException: Migration 0016_finding_document_links.sql was modified after being applied (checksum mismatch). Write a new migration instead.
(exit 1, real 0.840 s); schema_state identical ("STATE_UNCHANGED")
```

### 5.3 Multi-migration run: granularity is per migration
0016 restored to the original. Scratch `0017_drill_ok.sql` (`CREATE TABLE app.drill_ok`) and `0018_drill_fail.sql`
(`CREATE TABLE app.drill_should_not_exist; SELECT 1/0;`):
```
migrate failed: PostgresException: 22012: division by zero        (exit 1)
schema_migrations ≥ 0016: 0016_finding_document_links.sql, 0017_drill_ok.sql
drill_ok=app.drill_ok | drill_should_not_exist=absent
```
Earlier migrations in the same run stay committed. This is documented as roll-forward behaviour in runbooks §3 and ADR 0006.

## 6. Teardown
```
docker rm -f ios-drill-55466        → removed; `docker ps -a | grep -c ios-drill` = 0
```
No other container was touched (`ios-pgtest`, `ios-pgbench`, `invoiceos-local-*` untouched).
`git status` of the repository was clean apart from the documentation added in this commit. Build outputs are git-ignored.

## 7. Not covered by this drill (must be drilled separately before release)
- Blob store backup/restore and decrypt-after-restore (needs an encrypted object written through `ObjectStorage` with a real wrapped key).
- Master-key availability and loss scenario.
- Point-in-time recovery (platform feature, not provisioned).
- Restore under load and restore time at production data volume. The timings above are for a 355 KB dump and are **not** indicative.
- Full-cluster loss (globals restore + `bootstrap-roles`). Only database drop/restore with roles intact was exercised.
- Application processes (API/worker/gateways) against the restored DB. Only SQL-level checks and the migrator were run.
