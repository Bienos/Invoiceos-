# Operations runbooks: InvoiceOS Drop One

Status: draft (2026-12-09). These procedures were derived from the code. Where a procedure was **actually executed**, it links to the
drill record. Everything else is marked *not drilled*. The AWS reference infrastructure is not in the repository (no IaC), so platform
steps (RDS snapshots, PITR, S3 versioning) are written as **requirements**, not as tested commands.

Conventions: `$ADMIN_URL` = a superuser or BYPASSRLS identity (AWS: the RDS master user from the secret manager, used only by
operators/pipeline). `$OWNER_URL` = `invoiceos_owner`. Never paste secrets into tickets or chat.

## 1. Roles and identities you need

| Identity | Can | Must not be used for |
|---|---|---|
| admin (superuser / RDS master) | bootstrap roles, `pg_restore`, emergency fixes | runtime, routine backups |
| `invoiceos_backup` (optional, created by `bootstrap-roles` when `Bootstrap__Passwords__Backup` is set) | `pg_dump` (read-only, `BYPASSRLS`, member of `pg_read_all_data`, every transaction read-only) | writes, DDL, restore, runtime |
| `invoiceos_owner` | migrations (DDL), owner-policy fixes on `jobs`, `outage_declarations` | `pg_dump` (fails, see §2.1), runtime |
| `invoiceos_app` / `invoiceos_worker` / `invoiceos_gw_*` | runtime only | operator SQL |

## 2. Backup and restore

### 2.1 Logical backup (verified in drill)
Drilled on 2026-12-09 against PostgreSQL 17.12 (`postgres:17-alpine`, pinned digest from `infra/local/compose.yaml`), with a synthetic
dataset: docs/operations/drills/2026-12-restore-drill.md.

```bash
pg_dump  --dbname "$BACKUP_URL" -Fc -f invoiceos-$(date -u +%Y%m%dT%H%MZ).dump     # custom format, includes RLS policies, triggers, grants
sha256sum invoiceos-*.dump > invoiceos.dump.sha256                                # store next to the dump
```
Rules learned in the drill:
- **Dump as `invoiceos_backup`** (no superuser needed; verified on Compose 2026-12-10: data of 60 tables, 216/216 document rows;
  `BackupRoleTests`). Whether the RDS master user may grant `BYPASSRLS` is **not verified** (no AWS account used); if it cannot, use
  the master user for dumps until it is confirmed. Earlier rule: **dump with a superuser/BYPASSRLS identity.** As `invoiceos_owner`, `pg_dump` fails with `query would be affected by row-level
  security policy for table "ai_suggestions"`. Worse: with `--enable-row-security` the owner dump **silently omits all rows** of
  FORCE-RLS tables without an owner policy (drill: 0 of 250 document rows). Never use `--enable-row-security` for backups.
- `pg_dump` does not include roles. Back up globals separately **without passwords**:
  `pg_dumpall --dbname "$ADMIN_URL" --globals-only --no-role-passwords > globals.sql`. After a full-cluster loss, re-run
  `InvoiceOS.Migrator bootstrap-roles` with passwords from the secret manager. This also restores the role-level `statement_timeout`
  settings.
- Use `pg_restore --create` so the database-level ACLs (`REVOKE ALL … FROM PUBLIC`, `GRANT CONNECT …`) are restored. The drill showed
  the ACLs identical after restore.

### 2.2 Restore (verified in drill)
```bash
# 1. Stop API, worker and gateways (no writes during restore). 2. Keep the damaged DB for forensics if needed (rename instead of drop).
psql "$ADMIN_URL_postgres" -c 'ALTER DATABASE invoiceos RENAME TO invoiceos_damaged_<ts>'   # or DROP DATABASE … WITH (FORCE) after evidence is secured
pg_restore --dbname "$ADMIN_URL_postgres" --create --exit-on-error invoiceos-<ts>.dump
# 3. Verify (below), 4. run migrations (must report "0 applied" for a dump from the same release), 5. start gateways, API, then worker.
```
Post-restore verification (drill scripts: `verify_admin.sql`, `verify_app.sql` in the drill record):
1. Row counts per table equal the pre-backup counts, plus a content fingerprint (md5 over ordered document ids, amounts and hashes).
2. As `invoiceos_app` **without** context, `SELECT count(*)` on `app.documents`, `app.companies`, `app.audit_log`, `app.offices` and
   `app.jobs` returns 0.
3. Audit chain: as the admin/owner role `SELECT tenant_id FROM app.audit_heads h WHERE (SELECT broken_seq FROM
   app.audit_segment_verify(h.tenant_id, 0, '\x00'::bytea)) IS NOT NULL` returns no rows (the API `POST /api/o/{id}/audit/verify`
   does the same for one office). Then compare the chain with the external anchors (G-4, migration 0029):
   `dotnet InvoiceOS.Worker.dll --verify-audit-anchors [--tenant <office id>]` (Compose: `docker compose run --rm --no-deps worker
   --verify-audit-anchors`). Read-only; JSON report; **exit 1** on `HASH_MISMATCH` (history differs from what was anchored: treat as
   tampering, keep the restored DB for forensics), `CHAIN_BROKEN`, `ANCHOR_UNREADABLE_*` or `ANCHOR_MISSING_FROM_SINK`.
   `CHAIN_ENTRY_MISSING` is expected only after a restore to a point **older** than the last anchor: it lists audit entries that
   existed and were lost with the restore; record the seq range in the incident log. Do not start the worker before the report is
   reviewed (its next run anchors the restored head).
4. `InvoiceOS.Migrator migrate` prints `Migrations: 0 applied, N already present.`
5. `SELECT rolname, rolsuper, rolbypassrls FROM pg_roles WHERE rolname LIKE 'invoiceos_%'`: runtime roles are `f,f`; only `invoiceos_backup` (if created) is `f,t`.

### 2.3 Object storage (blobs): *not drilled*
- The DB stores only metadata (`app.objects.storage_key`, `sha256`, `key_id`). The ciphertext lives in the blob store
  (`FileSystemBlobStore` locally; `S3BlobStore` in the AWS reference: versioned bucket, deleted objects kept as noncurrent versions for
  `object_store_noncurrent_version_days`, default 35).
- A DB restore to time T needs blobs **at least as new as T**. Blobs are write-once (`PutAsync` never overwrites a key); the worker
  deletes blobs only for office erasure, expired exports and after re-encryption (the old key's blob). A DB restored to T may
  therefore reference a blob deleted after T: on AWS, restore that blob from its noncurrent S3 version (kept
  `object_store_noncurrent_version_days`, default 35) before starting the services, then run the blob check below. Restore order:
  **blobs first, then DB**. A separate backup account (or Object Lock) is not deployed; it is a release decision.
- **Post-restore blob check (gap OPS-1 fixed, migration 0028):** run the worker image once with the worker's configuration:
  `dotnet InvoiceOS.Worker.dll --check-storage [--sample N] [--tenant <office id>]` (Compose: `docker compose run --rm --no-deps
  worker --check-storage --sample 200`). Read-only. It checks that every `app.objects` row has its blob (rows erased by retention,
  `app.object_erasures`, are skipped), decrypts a random sample of N objects (default 50, 0 = existence only) and compares the SHA-256
  and size recorded at write time, and lists blobs with no row (orphans) and leftover `.tmp-` uploads. Output is a JSON report with
  counts and at most 200 object ids. **Exit 1** on any missing blob or failed decryption/hash: stop and restore again (blobs first,
  then DB). Orphans alone exit 0; they are expected when blobs were backed up after the DB. Deleting orphans is a manual decision.
  Tests: `StorageConsistencyCheckTests`; run on the Compose stack 2026-12-10 (106 objects, 20 sampled, exit 0).
- Tenant keys are in the DB (`app.tenant_keys`, wrapped). **The master key must be available**: restoring the DB without the master key
  that wrapped those keys makes every blob unreadable. Back up the master key reference, not the key. In KMS, the key must never be
  scheduled for deletion while backups that depend on it exist.

### 2.4 Point-in-time restore (PITR): *not drilled; platform requirement*
- AWS requirement (to be codified in IaC): RDS automated backups with a PITR window `[proposal: 35 days; requires privacy review against
  erasure obligations]`, plus manual snapshots before every migration.
- Procedure: restore to a **new** instance at `T_incident − ε`. Verify it with §2.2 steps 1–5 on the new instance. Switch connection
  strings (the secret manager entries for each role). Keep the old instance read-only for forensics.
- KSeF caveat: after a PITR, invoices sent to KSeF after T exist in KSeF but not in the DB. Run a KSeF sync for affected companies, and
  treat any invoice in `Approved`/`Queued` with a matching KSeF document as **already issued**. Never resend without reconciliation
  (incident-response §4).
- Erasure caveat: re-apply deletions recorded after T (gap R-7, no tooling).

### 2.5 Schedule (proposal)
| What | Frequency | Retention | Verified by |
|---|---|---|---|
| RDS automated backup + PITR | continuous | `[35 d]` | quarterly restore drill |
| Logical `pg_dump -Fc` to the backup account | daily | `[N]` | monthly restore of the latest dump into a scratch instance, using §2.2 checks |
| Blob store | versioning + replication | ≥ DB backups | quarterly sample-decrypt check |
| Globals (`--no-role-passwords`) | on change | as DB | — |

## 3. Migrations: forward-only, checksummed; rollback = roll forward or restore

Code facts (`src/Infrastructure/Database/MigrationRunner.cs`):
- Migrations are embedded SQL (`src/Infrastructure/Database/Migrations/NNNN_name.sql`), applied in version order as `invoiceos_owner`,
  **each in its own transaction**, under a session advisory lock (`0x1A01CE05`). Each is recorded in
  `invoiceos_meta.schema_migrations(version, name, sha256, applied_at)`.
- A changed, already-applied file fails the run (`checksum mismatch … Write a new migration instead.`) **before** anything is applied.
- There are **no down migrations**.

Drill results (docs/operations/drills/2026-12-restore-drill.md §5):
- A failing migration (DDL + data + `RAISE`) left **no trace**: `schema_migrations` unchanged and the schema-only dump hash identical.
  No advisory lock was left behind.
- An edited applied migration was refused, with state unchanged.
- In a run of `0017` (valid) then `0018` (failing), `0017` **stayed applied** and `0018` was rolled back. Partial progress happens at
  migration granularity.

Procedure for a release that contains migrations:
1. Before deploy: take a manual snapshot (or `pg_dump -Fc`, §2.1) and record its id in the release ticket.
2. Run `InvoiceOS.Migrator migrate` as a one-shot task **before** rolling out the new API/worker/gateway images.
3. Migrations must be **backward compatible with the previous application version** (expand/contract). Add columns as nullable or with
   defaults; never drop or rename in the same release that stops using them. This is what allows step 5a.
4. If `migrate` fails: the failing migration rolled back, and earlier ones in the same run are committed. Fix by adding a **new**
   migration. Never edit an applied file or delete rows from `schema_migrations`.
5. If the new release misbehaves after migrating:
   a. **Roll back the application images** (allowed by rule 3) and keep the schema, or
   b. **Roll forward** with a corrective migration, or
   c. as a last resort, **restore** the pre-deploy snapshot (§2.2/§2.4). This loses writes made since, so the KSeF caveat in §2.4
      applies.
6. A checksum mismatch in production means someone changed a migration file after release. Stop and investigate. Do not "fix" the
   recorded checksum.

## 4. Membership revocation (verified by tests, not drilled operationally)
- API: `DELETE /api/o/{officeId}/members/{userId}` (needs `OfficeMembersManage`; you cannot revoke yourself; the last Owner cannot be
  revoked; only an Owner may revoke an Owner). `OfficeService.RevokeMemberAsync`.
- Effects in one transaction: membership `REVOKED`, all company grants revoked (`app.membership_revoke_cascade`), audit
  `membership.revoked`. Next request from that user for that office → 404. Jobs they requested fail at commit with `REQUESTER_REVOKED`.
  Tests: `TenantIsolationTests.Grants_respect_role_ceiling_and_membership_revocation_cascades_immediately`,
  `JobsTests.Kill_switch_requester_revocation_and_connection_epoch_stop_jobs`.
- Re-admission only through a new invitation (`accept_invitation`, bound to the verified e-mail since `0011`).
- Additionally disable the user at the IdP when the person leaves the office entirely. Sessions are not server-revocable (IR-2).

## 5. Key rotation

### 5.1 Data Protection keys (cookies, antiforgery), table `app.dataprotection_keys`
- Generation and rotation are automatic: ASP.NET Core's key manager creates a new key before expiry (default lifetime 90 days). Each
  key's XML is envelope-encrypted with the master key (`MasterKeyXmlEncryptor`) and appended (the API role may only SELECT/INSERT).
  All API instances share the ring (test `ApiHostingTests.Session_and_antiforgery_survive_across_api_instances_with_encrypted_key_ring`).
- **Emergency revocation (forces global logout; gap OPS-2 fixed):** run the API image once with the API's configuration:
  `dotnet InvoiceOS.Api.dll --revoke-dataprotection-keys "<reason>"` (Compose: `docker compose run --rm --no-deps api
  --revoke-dataprotection-keys "<reason>"`; AWS: an ECS run-task of the API task definition with the command overridden). It calls
  `IKeyManager.RevokeAllKeys` (a `<revocation>` element with the reason is appended; no rows are deleted) and creates a new key at once.
  Without a reason it exits 2. **Then restart every API instance**: running instances cache the key ring and would keep accepting old
  cookies until their next refresh. Every user signs in again; per-user sessions can also be ended with `POST /api/auth/logout-all`.
- Tests: `ApiHostingTests.Revoking_all_data_protection_keys_invalidates_existing_cookies_and_new_logins_work`; command run against
  the local Compose stack (2026-12-10).

### 5.2 Platform master key (wraps tenant data keys and Data Protection keys)
- Providers: `AwsKmsMasterKeyProvider` (`Platform:KmsKeyId`, reference `aws-kms:<key id>`) or, outside Production,
  `LocalMasterKeyProvider` (`Platform:LocalMasterKey`, `Platform:LocalMasterKeyRef`). Each wrapped key records the reference it was
  wrapped under.
- **AWS KMS automatic rotation** of a symmetric key keeps old key material for decrypt under the same key id. Routine annual rotation
  therefore needs no re-wrap and no configuration change.
- **Switching to a different master key** (new KMS key, local → KMS, or a new local key; gap OPS-3 fixed by migration 0027):
  1. Set the new key as current (`Platform__KmsKeyId` or `Platform__LocalMasterKey`/`...Ref`) and list the old one as retired on
     **every** API and worker instance: `Platform__RetiredKmsKeyIds__0=<old key id>` or
     `Platform__RetiredLocalMasterKeys__0__Key=<base64>` with `...__0__Ref=<old ref>`. Retired keys are decrypt-only
     (`MasterKeyRing`); new wraps always use the current key. A retired reference equal to the current one, or listed twice, stops
     start-up.
  2. Deploy. The worker scheduler re-wraps up to 200 tenant data keys per hour (`MasterKeyRewrapper`, functions
     `app.tenant_keys_for_rewrap` / `app.rewrap_tenant_key`, worker role only, compare-and-swap on the old reference). The data key
     itself does not change, so no object is re-encrypted. A key that cannot be unwrapped is left untouched and logged
     ("Master-key re-wrap: ... failed=N").
  3. Check progress as the worker role: `SELECT * FROM app.master_key_refs();` Remove a retired key from configuration only when its
     reference no longer appears.
  4. **Data Protection keys** (`app.dataprotection_keys`) are not re-wrapped: they unwrap through the same ring, and the key manager
     creates new keys under the current master key. Keep the retired master key configured until every Data Protection key wrapped
     under it has expired (default key lifetime 90 days plus the cookie lifetime). Removing it earlier logs every user out; this path is
     **not verified**.
- Tests: `KeyRotationTests.Worker_rewraps_keys_from_a_retired_master_key_and_objects_still_decrypt`, `MasterKeyRingTests`.

### 5.3 Tenant data keys (`app.tenant_keys`)
- One `ACTIVE` key per tenant (unique index); older keys are `DECRYPT_ONLY`. Gap OPS-4 fixed by migration 0027.
- **Rotate:** a user with `OfficeSecurityManage` (Owner, SecurityAdmin) calls `POST /api/o/{officeId}/security/data-key/rotate`
  (UI: Bezpieczeństwo → wyłącznik → "Zrotuj klucz danych"). `app.rotate_tenant_key` requires a tenant **and** user context, marks
  the current key `DECRYPT_ONLY` with `rotated_at`, inserts a new `ACTIVE` key and the API writes audit `security.data_key_rotated`.
- New objects use the new key; existing objects stay readable under the `DECRYPT_ONLY` key until they are re-encrypted.
- **Re-encryption (migration 0032, always on):** every hour the worker (`KeyRetirementService`, `Platform:ReencryptBatchSize`, default
  200 objects per run) takes objects whose key is `DECRYPT_ONLY`, decrypts each one and checks its recorded SHA-256 and size, encrypts
  it under the `ACTIVE` key into a **new** blob, decrypts that blob again and checks it, then swaps `storage_key`/`key_id` with
  `app.record_object_reencryption` (compare-and-swap; the immutability trigger allows only these two columns, only inside that
  function) and deletes the old blob. Object id, hash, size and every other column stay unchanged. Audit
  `security.objects_reencrypted` (count per office per run). Erased export objects and offices with an approved erasure are skipped.
  An object that fails verification is left on its old key and logged ("Re-encryption of object ... failed"); investigate it with
  `--check-storage` (§2.2) before anything else. A crash leaves at most an orphan blob (reported, never fails the storage check).
  Readers that resolved the old blob just before the swap re-read the row and follow the object.
- **Key destruction (crypto-shredding, disabled by default):** set `Platform__TenantKeyDestructionGraceDays` (no default; decide how long
  a retired key must stay usable, at least as long as you may restore a backup that references the old blobs). A `DECRYPT_ONLY` key
  retired at least that many days ago and referenced by no object that still has a blob becomes `DESTROYED`, its wrapped bytes are
  cleared and audit `security.data_key_destroyed` is written. **Irreversible.** Database backups taken earlier still contain the wrapped
  key until they expire; old blob copies in backups or S3 versions become unreadable only after that.
- Progress, as the worker role: `SELECT * FROM app.key_retirement_status();` (`decrypt_only_keys`, `objects_pending`, `destroyed_keys`).
- Tests: `KeyRotationTests.Rotating_the_tenant_key_keeps_old_objects_readable_and_new_objects_use_the_new_key`,
  `...Rotation_requires_security_permission_and_acts_only_on_the_callers_tenant`, `KeyRetirementTests` (4: re-encryption and
  grace-gated destruction, referenced or corrupt objects keep their key, database guards, reader racing the swap).
  Compose 2026-12-10: the E2E journey rotated an office key; the worker re-encrypted its 11 objects; `--check-storage --sample 200`
  decrypted all 172 objects with 0 orphans.

### 5.4 Gateway sealing keys and HMAC secrets
- Sealing: add the new key to `Gateway__CredentialKeys__<ref>`, set `Gateway__ActiveCredentialKeyRef=<ref>`, and keep old refs listed.
  Old ciphertext stays readable (test `GatewayCoreTests.Rotation_keeps_old_ciphertext_readable_and_unknown_keys_fail`). **No re-seal
  job exists**, so an old key can only be removed after every credential sealed with it was replaced or revoked. Check first:
  `SELECT key_ref, count(*) FROM app.connection_secrets GROUP BY 1` (admin).
- HMAC secrets (`Gateway__HmacSecret` / `Gateways__ReadSecret|WriteSecret`): only one secret is accepted at a time, so rotation needs a
  brief coordinated restart of the gateway and its callers. Calls in between fail with 401 (`GATEWAY_AUTH_FAILED`) and are retried by
  jobs. A send in flight during the switch becomes `SubmittedUnknown` → reconciled. *Not drilled.*

### 5.5 Database role passwords
`InvoiceOS.Migrator bootstrap-roles` with new `Bootstrap__Passwords__*` (it `ALTER`s existing roles), then roll each process's connection
string. Old connections keep working until they reconnect.

## 6. Stuck jobs and leases

Facts: `app.claim_jobs` requeues `RUNNING` jobs whose lease expired, or dead-letters them when `attempts >= max_attempts`. Heartbeats
extend leases. A worker that lost its lease cannot commit (`JOB_FENCE_LOST`). Deferrals are capped at 1000 → `DEAD`
(`DEFERRAL_LIMIT`).

Signals (migration 0024, `infra/aws/monitoring.tf`): every scheduler tick (30 s) the worker logs one JSON line with
`"EventId":4100` and `State` = `{Ready, Deferred, Running, Dead24h, OldestReadySeconds}` (counts only, from `app.job_backlog()`;
deferred jobs are not backlog). Alarm `…-job-backlog-age` fires when the oldest runnable job waited > 900 s **or no line arrived for
15 minutes** (worker scheduler not running); alarm `…-job-dead` ("Dead jobs") fires when a job became DEAD in the last 24 h. The worker
container is unhealthy (ECS replaces it) when its loop heartbeat (`/tmp/invoiceos-worker.heartbeat`, checked by
`dotnet InvoiceOS.Worker.dll --healthcheck`) is older than 900 s. Example line verified from the local Compose worker on 2026-12-09:
`{"EventId":4100,"LogLevel":"Information","Category":"InvoiceOS.Infrastructure.Jobs.JobScheduler","Message":"Job backlog ready=0 deferred=6 …","State":{"Ready":0,"Deferred":6,…}}`

Diagnosis (admin or owner; `app.jobs` RLS is not forced, so the owner sees all rows):
```sql
SELECT status, kind, count(*), min(created_at) AS oldest FROM app.jobs WHERE status IN ('QUEUED','RUNNING','DEAD') GROUP BY 1,2;  -- = app.job_stats()
SELECT id, tenant_id, company_id, kind, attempts, max_attempts, deferrals, lease_owner, lease_expires_at, last_error_code
FROM app.jobs WHERE status = 'RUNNING' AND lease_expires_at < now() - interval '5 minutes';  -- should be empty while a worker is up
SELECT kind, last_error_code, count(*) FROM app.jobs WHERE status IN ('DEAD','FAILED') AND finished_at > now() - interval '1 day' GROUP BY 1,2;
```
- Expired leases are reclaimed automatically on the next claim round. If they are not, check that a worker is running and its DB
  connectivity (`Worker round failed: … backing off` in logs).
- Queued jobs not claimed: check the office/company kill switch, `archived_at`, `job_kind_limits.max_per_company` with a RUNNING job of
  the same kind, and `run_after` in the future.
- Requeue a DEAD job (owner, four-eyes):
  `UPDATE app.jobs SET status='QUEUED', attempts=0, run_after=now(), last_error_code='MANUAL_REQUEUE', finished_at=NULL WHERE id='<id>' AND status='DEAD';`
  **Never requeue `ksef.submit`**. Its correct continuation is reconciliation (incident-response §4). `SubmissionProcessor.SubmitAsync`
  also refuses to create a second open attempt.
- Never edit `fencing_token` or `lease_*` by hand on a RUNNING job.

## 7. KSeF outage declaration
- Offline issuance modes (`OfflineUnavailability|Emergency`) need an **ACTIVE** row in `app.outage_declarations`. Runtime roles see
  ACTIVE rows only (RLS, migration 0025) and cannot write. Declarations are entered with the migrator image as a one-off task that
  connects as `invoiceos_owner`, **four-eyes**: one operator proposes (PENDING), a different operator approves (ACTIVE) or rejects.
  The database refuses a decision by the proposer (`OUTAGE_FOUR_EYES`), a reference that is not an https URL on a `gov.pl` host
  (`OUTAGE_REFERENCE_NOT_OFFICIAL`) and a start date more than one day ahead. Operator names are recorded as given; the authenticated
  identity is the cloud principal that ran the task (CloudTrail `RunTask`).
- Preconditions: an **official** MF announcement exists (MF/KSeF status page or BIP). Record its exact URL. Do not declare on
  the basis of our own errors or timeouts: those are handled by retries and reconciliation.
```
InvoiceOS.Migrator outage-propose --mode OfflineUnavailability --start YYYY-MM-DD [--end YYYY-MM-DD] [--total-failure true] \
    --reference https://…gov.pl/… --environment PROD --operator <name-1>
InvoiceOS.Migrator outage-approve --id <id> --operator <name-2>      # or outage-reject
InvoiceOS.Migrator outage-close   --id <id> --end YYYY-MM-DD --operator <name>
InvoiceOS.Migrator outage-list
```
  (Verified against the local Compose database on 2026-12-09: propose → self-approve refused with exit 1 → reject by a second operator.)
- Deadlines are computed by domain code (`UT:Common/CommonTests.Offline_deadlines_follow_mf_documented_example`,
  `…Emergency_mode_resets_on_new_announcement_and_total_failure_lifts_obligation`). Verify current MF rules before use. Do not rely on
  this runbook for legal deadlines.
- Close the declaration (`end_date`) when MF announces the end. Offline-issued invoices (`OfflineIssued`) are then submitted through the
  normal fenced path.
- Communication: incident-response §7.3.

## 9. Office erasure (end of contract or customer request; migration 0030)
Disabled until `Platform__TenantErasureGraceDays` is set on the worker (the period between approval and execution must be decided
with legal counsel; minimum 1). Proposal and approval work while it is disabled; nothing is deleted.
1. Confirm in writing (ticket) that the contract ended or the customer asked for erasure, that the offboarding export was offered
   (`OFFBOARDING` data export) and that no legal hold or authority request applies.
2. Operator A: `InvoiceOS.Migrator erasure-propose --office <id> --reason CONTRACT_ENDED|CUSTOMER_REQUEST --ticket <ref> --operator <name>`.
3. Operator B (different person; the database refuses the proposer): `erasure-approve --id <id> --operator <name>`. From this moment
   the office is frozen: kill switch on (no sync, no writes), every membership revoked, queued jobs cancelled.
   `erasure-reject` / `erasure-cancel` stop it before execution; a cancelled office stays frozen and members must be invited again.
4. After the grace period the worker deletes the office's blobs, then every row of the office in one transaction (originals,
   invoices, audit log, anchors in the database, wrapped keys), the office row and members who belong to no other office. Anything
   under `legal_hold` sets the request to `BLOCKED_LEGAL_HOLD` and nothing is deleted until the hold is lifted.
5. `erasure-list` shows `EXECUTED` with the blob count; `app.tenant_erasures.rows_erased` holds per-table counts (no personal data).
   `--verify-audit-anchors` reports the office's external anchors as erased, not as tampering.
6. Not covered: the user accounts at the OIDC provider (delete there), database backups/snapshots/PITR and blob backups (they expire
   by their own retention; a restore older than the erasure must be followed by repeating the erasure), external audit anchors (hashes
   only, expire with Object Lock).

## 10. Product telemetry report (aggregate only; migrations 0006, 0033, 0034)

- `dotnet InvoiceOS.Migrator.dll telemetry-report [--days N]` (owner connection, default 30 days, 1–366) prints per metric the sum
  of daily counts (events) or the latest value (gauge `weekly_active_office`), and four same-window ratios. Ratios are **not
  cohorts** (an office created before the window can reach a milestone inside it); a zero denominator prints "n/a", not 0 %.
- What is counted: `office_created`, `trial_started` (subscription inserted as Trialing), the first time an office reaches each
  milestone (`first_company`, `first_connection`, `first_import`, `first_sync`, `first_recon`, `first_rule_set`, `first_invoice`;
  derived from `app.onboarding_steps`, so at most once per office), `subscription_activated`, and `weekly_active_office` (offices
  with an active member who signed in during the last 7 days, refreshed hourly by the worker). `support_request` (each new support
  request, since 0035; support cost = requests per week, see §11).
- Nothing else: no office, user, NIP, amount or free text; metric names are CHECK-constrained. DEMO offices are counted like any
  other, so on an environment with demos the numbers include them.
- Compose: `docker compose -f infra/local/compose.yaml run --rm --no-deps migrate telemetry-report --days 7`.

## 11. Support requests (migration 0035)

Members file requests on the **Pomoc** page (category, optional company they can access, subject ≤200, message ≤4000). They see
their own requests; office-scope members (owner, security admin) see all of the office's. At most 20 open requests per member.
The page warns not to paste invoices, account numbers, passwords, tokens or login codes.

Operators work them with the migrator (owner connection; never with the runtime role, which is refused `42501`):
- `support-list [--status OPEN|ANSWERED|CLOSED]` (default OPEN): metadata only (id, office, category, subject, status, whether read).
- `support-open --id <uuid> --operator "<name>"`: prints the message. **Each open is written to the office's own audit log**
  (`support.read_by_operator`, actor kind `operator`, operator name in details) and the customer sees "Odczytane przez wsparcie".
- `support-answer --id <uuid> --operator "<name>" --answer "<text>" [--close true]`: one answer per request (a closed request is
  refused), audited as `support.answered` / `support.answered_and_closed`; the member sees it on the Pomoc page.
- Operator names are free text (3–100 chars) recorded for accountability; use your real name, not a shared account.
- Do not copy request contents into external tickets, chat or AI tools. If a request contains credentials or customer data, answer
  asking the customer to rotate/withdraw them; the row is erased with the office (§9), there is no separate deletion.
- Compose: `docker compose -f infra/local/compose.yaml run --rm --no-deps migrate support-list`.

## 8. Gap register (operations)
| Id | Gap |
|---|---|
| OPS-1 | Fixed (migration 0028): `--check-storage` command of the worker image (§3). No automatic orphan clean-up. |
| OPS-2 | Fixed: `--revoke-dataprotection-keys "<reason>"` command of the API image (§5.1). Instances must be restarted afterwards. |
| OPS-3 | Fixed (migration 0027): retired master keys are decrypt-only via `MasterKeyRing`; the worker re-wraps tenant data keys hourly (§5.2). Data Protection keys are not re-wrapped; removal of a retired key before they expire is not verified. |
| OPS-4 | Fixed (migrations 0027, 0032): API/UI rotation by `OfficeSecurityManage`, hourly verified re-encryption of existing objects, key destruction after `Platform:TenantKeyDestructionGraceDays` (disabled while unset) (§5.3). |
| OPS-5 | Fixed (migration 0025): four-eyes operator commands in the migrator image (`OutageDeclarationTests`). No web UI for operators. |
| OPS-6 | Partly fixed (migration 0023): the worker scheduler hourly purges finished jobs of re-runnable kinds older than `Platform:JobRetentionDays` (default 30, minimum 7) and erases blobs of expired exports. Rows of financial-write kinds (`ksef.submit`, `ksef.reconcile_submission`, `rules.apply`, `billing.recurring`) and of unlisted kinds are kept as duplicate-issue protection until a legal retention period is set. |
| OPS-8 | Fixed (migration 0029): the worker anchors each tenant's verified audit-chain head hourly to S3 Object Lock (COMPLIANCE; file sink locally, not WORM) and `--verify-audit-anchors` compares the chain with the anchors (§2.2 step 3). Alarm `audit-anchor-problem` on worker EventId 4200. Retention period of anchors needs legal confirmation. |
| OPS-9 | Fixed (migration 0030): four-eyes office erasure (§9), disabled until the grace period is configured. Age-based retention of single documents in an active office is not implemented. |
| OPS-7 | PITR, snapshot, blob-versioning and backup-account settings exist only as requirements (no IaC). |
