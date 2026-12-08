-- 0007 security: forced row-level security, least-privilege grants per runtime role, SECURITY DEFINER entry points for
-- identity resolution, office creation, invitations, job claiming with leases/fencing/fairness, and gateway credential access.
--
-- Threat boundary (documented in docs/security/THREAT_MODEL.md): RLS limits the blast radius of query-scoping bugs in trusted
-- application code. It does not protect against a compromised runtime process that can set its own context.

-- Office-wide metadata scope (company list, grants, audit) for principals with office-level permissions. Set by the API only.
CREATE FUNCTION app.office_scope() RETURNS boolean LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT coalesce(current_setting('app.office_scope', true), '') = 'on' $$;

-- Mirror of Domain.Security.RolePermissions.CompanyCeiling (parity asserted by integration test).
CREATE FUNCTION app.role_company_ceiling(p_role text) RETURNS bigint LANGUAGE sql IMMUTABLE PARALLEL SAFE
AS $$ SELECT CASE p_role WHEN 'Owner' THEN 16383 WHEN 'Accountant' THEN 15359 WHEN 'Reviewer' THEN 717 WHEN 'ReadOnly' THEN 1 ELSE 0 END::bigint $$;

CREATE FUNCTION app.company_grants_ceiling() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE r text;
BEGIN
  SELECT role INTO r FROM app.memberships WHERE tenant_id = NEW.tenant_id AND user_id = NEW.user_id AND status = 'ACTIVE';
  IF r IS NULL THEN RAISE EXCEPTION 'grant requires an active membership' USING ERRCODE = 'check_violation'; END IF;
  IF (NEW.permissions & ~app.role_company_ceiling(r)) <> 0 THEN
    RAISE EXCEPTION 'grant exceeds role ceiling for %', r USING ERRCODE = 'check_violation';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER company_grants_ceiling_biu BEFORE INSERT OR UPDATE ON app.company_grants FOR EACH ROW
  WHEN (NEW.revoked_at IS NULL) EXECUTE FUNCTION app.company_grants_ceiling();

-- Revoking a membership revokes all its company grants in the same transaction.
CREATE FUNCTION app.membership_revoke_cascade() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
BEGIN
  IF NEW.status = 'REVOKED' AND OLD.status <> 'REVOKED' THEN
    UPDATE app.company_grants SET revoked_at = now(), revoked_by = NEW.revoked_by
     WHERE tenant_id = NEW.tenant_id AND user_id = NEW.user_id AND revoked_at IS NULL;
  END IF;
  IF NEW.status = 'ACTIVE' AND OLD.status = 'REVOKED' AND coalesce(current_setting('app.readmission', true), '') <> 'on' THEN
    RAISE EXCEPTION 'revoked membership cannot be reactivated; send a new invitation' USING ERRCODE = 'check_violation';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER memberships_revoke_au AFTER UPDATE ON app.memberships FOR EACH ROW EXECUTE FUNCTION app.membership_revoke_cascade();

-- ---------------------------------------------------------------------------------------------
-- Row-level security
-- ---------------------------------------------------------------------------------------------
DO $rls$
DECLARE t record;
BEGIN
  -- Company-scoped data plane: tenant AND granted company.
  FOR t IN
    SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname = 'app' AND c.relkind = 'r'
      AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'tenant_id' AND NOT a.attisdropped)
      AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'company_id' AND NOT a.attisdropped)
      AND c.relname NOT IN ('jobs','audit_log','company_grants')
  LOOP
    EXECUTE format('ALTER TABLE app.%I ENABLE ROW LEVEL SECURITY', t.relname);
    EXECUTE format('ALTER TABLE app.%I FORCE ROW LEVEL SECURITY', t.relname);
    EXECUTE format('CREATE POLICY tenant_company ON app.%I USING (tenant_id = app.tenant_id() AND company_id = ANY (app.company_ids())) '
                   'WITH CHECK (tenant_id = app.tenant_id() AND company_id = ANY (app.company_ids()))', t.relname);
  END LOOP;
END
$rls$;

ALTER TABLE app.offices ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.offices FORCE ROW LEVEL SECURITY;
CREATE POLICY office_self ON app.offices USING (id = app.tenant_id()) WITH CHECK (id = app.tenant_id());

ALTER TABLE app.memberships ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.memberships FORCE ROW LEVEL SECURITY;
CREATE POLICY memberships_tenant ON app.memberships USING (tenant_id = app.tenant_id())
  WITH CHECK (tenant_id = app.tenant_id() AND app.office_scope());

ALTER TABLE app.users ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.users FORCE ROW LEVEL SECURITY;
CREATE POLICY users_visible ON app.users USING (
  id = app.user_id() OR EXISTS (SELECT 1 FROM app.memberships m WHERE m.user_id = users.id AND m.tenant_id = app.tenant_id()));

ALTER TABLE app.invitations ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.invitations FORCE ROW LEVEL SECURITY;
CREATE POLICY invitations_tenant ON app.invitations USING (tenant_id = app.tenant_id() AND app.office_scope())
  WITH CHECK (tenant_id = app.tenant_id() AND app.office_scope());

-- Companies: granted companies, or all office companies for office-scope principals (metadata only).
ALTER TABLE app.companies ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.companies FORCE ROW LEVEL SECURITY;
CREATE POLICY companies_visible ON app.companies
  USING (tenant_id = app.tenant_id() AND (id = ANY (app.company_ids()) OR app.office_scope()))
  WITH CHECK (tenant_id = app.tenant_id() AND (id = ANY (app.company_ids()) OR app.office_scope()));

ALTER TABLE app.company_grants ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.company_grants FORCE ROW LEVEL SECURITY;
CREATE POLICY grants_visible ON app.company_grants
  USING (tenant_id = app.tenant_id() AND (user_id = app.user_id() OR app.office_scope()))
  WITH CHECK (tenant_id = app.tenant_id() AND app.office_scope());

ALTER TABLE app.audit_log ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.audit_log FORCE ROW LEVEL SECURITY;
CREATE POLICY audit_read ON app.audit_log FOR SELECT
  USING (tenant_id = app.tenant_id() AND (app.office_scope() OR company_id = ANY (app.company_ids())));
CREATE POLICY audit_insert ON app.audit_log FOR INSERT WITH CHECK (tenant_id = app.tenant_id());

ALTER TABLE app.audit_heads ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.audit_heads FORCE ROW LEVEL SECURITY;
-- Only the trigger (SECURITY DEFINER, owner) touches heads; owner policy keeps FORCE meaningful for every other role.
CREATE POLICY audit_heads_owner ON app.audit_heads TO invoiceos_owner USING (true) WITH CHECK (true);

ALTER TABLE app.tenant_keys ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.tenant_keys FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_keys_tenant ON app.tenant_keys USING (tenant_id = app.tenant_id()) WITH CHECK (tenant_id = app.tenant_id());
CREATE POLICY tenant_keys_owner ON app.tenant_keys TO invoiceos_owner USING (true) WITH CHECK (true);

ALTER TABLE app.subscriptions ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.subscriptions FORCE ROW LEVEL SECURITY;
CREATE POLICY subscriptions_tenant ON app.subscriptions USING (tenant_id = app.tenant_id()) WITH CHECK (tenant_id = app.tenant_id());
CREATE POLICY subscriptions_owner ON app.subscriptions TO invoiceos_owner USING (true) WITH CHECK (true);

ALTER TABLE app.usage_monthly ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.usage_monthly FORCE ROW LEVEL SECURITY;
CREATE POLICY usage_tenant ON app.usage_monthly USING (tenant_id = app.tenant_id()) WITH CHECK (tenant_id = app.tenant_id());

ALTER TABLE app.onboarding_steps ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.onboarding_steps FORCE ROW LEVEL SECURITY;
CREATE POLICY onboarding_tenant ON app.onboarding_steps USING (tenant_id = app.tenant_id()) WITH CHECK (tenant_id = app.tenant_id());
CREATE POLICY onboarding_owner ON app.onboarding_steps TO invoiceos_owner USING (true) WITH CHECK (true);

-- Owner policies needed by SECURITY DEFINER functions on FORCEd tables.
CREATE POLICY offices_owner ON app.offices TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY memberships_owner ON app.memberships TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY users_owner ON app.users TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY invitations_owner ON app.invitations TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY companies_owner ON app.companies TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY grants_owner ON app.company_grants TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY audit_owner ON app.audit_log TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY connections_owner ON app.connections TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY connection_secrets_owner ON app.connection_secrets TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY company_settings_owner ON app.company_settings TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY invoices_owner ON app.invoices TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY invoice_approvals_owner ON app.invoice_approvals TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY submission_attempts_owner ON app.submission_attempts TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY ksef_sessions_owner ON app.ksef_sessions TO invoiceos_owner USING (true) WITH CHECK (true);

-- Jobs: RLS enabled (not forced). Runtime roles enqueue/read within tenant scope; state transitions only via the owner-defined
-- functions below. Owner (the definer) is the only principal that sees across tenants, and only through those functions.
ALTER TABLE app.jobs ENABLE ROW LEVEL SECURITY;
CREATE POLICY jobs_tenant ON app.jobs
  USING (tenant_id = app.tenant_id() AND (company_id IS NULL OR company_id = ANY (app.company_ids())))
  WITH CHECK (tenant_id = app.tenant_id() AND (company_id IS NULL OR company_id = ANY (app.company_ids())));
ALTER TABLE app.job_fairness ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.job_kind_limits ENABLE ROW LEVEL SECURITY;
CREATE POLICY job_kind_limits_read ON app.job_kind_limits FOR SELECT USING (true);

-- Provider-level tables without tenant payload.
ALTER TABLE app.outage_declarations ENABLE ROW LEVEL SECURITY;
CREATE POLICY outages_read ON app.outage_declarations FOR SELECT USING (true);
ALTER TABLE app.payment_webhook_events ENABLE ROW LEVEL SECURITY;
CREATE POLICY webhook_inbox ON app.payment_webhook_events USING (true) WITH CHECK (true);
ALTER TABLE app.telemetry_daily ENABLE ROW LEVEL SECURITY;
CREATE POLICY telemetry_rw ON app.telemetry_daily USING (true) WITH CHECK (true);

-- ---------------------------------------------------------------------------------------------
-- Grants (deny by default)
-- ---------------------------------------------------------------------------------------------
REVOKE ALL ON ALL TABLES IN SCHEMA app FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA app FROM PUBLIC;
ALTER DEFAULT PRIVILEGES FOR ROLE invoiceos_owner IN SCHEMA app REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

GRANT EXECUTE ON FUNCTION app.tenant_id(), app.company_ids(), app.user_id(), app.actor_kind(), app.office_scope(),
  app.audit(text, text, text, uuid, jsonb), app.audit_verify(uuid), app.audit_canonical(app.audit_log), app.role_company_ceiling(text)
  TO invoiceos_app, invoiceos_worker;
GRANT EXECUTE ON FUNCTION app.tenant_id(), app.company_ids(), app.user_id() TO invoiceos_gw_read, invoiceos_gw_write;

-- Mutable business tables (no DELETE: state changes are recorded, not erased).
DO $grants$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['offices','companies','company_settings','company_grants','memberships','invitations','connections',
    'source_snapshots','ksef_sync_cursors','ksef_export_runs','import_jobs','recon_runs','findings','bank_statements','bank_transactions',
    'payment_links','month_end_reports','chart_versions','rule_sets','rule_simulations','approvals','posting_proposals','erp_exports',
    'ai_suggestions','customers','catalog_items','number_series','number_series_counters','invoices','invoice_approvals','ksef_sessions',
    'submission_attempts','recurring_schedules','recurring_occurrences','subscriptions','usage_monthly','onboarding_steps','data_exports',
    'payment_webhook_events','telemetry_daily']
  LOOP
    EXECUTE format('GRANT SELECT, INSERT, UPDATE ON app.%I TO invoiceos_app, invoiceos_worker', t);
  END LOOP;
  -- Append-only / immutable tables: insert + read only.
  FOREACH t IN ARRAY ARRAY['documents','objects','audit_log','finding_events','invoice_versions','tenant_keys']
  LOOP
    EXECUTE format('GRANT SELECT, INSERT ON app.%I TO invoiceos_app, invoiceos_worker', t);
  END LOOP;
END
$grants$;
GRANT SELECT, INSERT, UPDATE, DELETE ON app.chart_accounts TO invoiceos_app, invoiceos_worker;
GRANT SELECT ON app.users TO invoiceos_app, invoiceos_worker;
GRANT SELECT, INSERT ON app.jobs TO invoiceos_app, invoiceos_worker;
GRANT SELECT ON app.job_kind_limits, app.outage_declarations TO invoiceos_app, invoiceos_worker;
-- connection_secrets, audit_heads, job_fairness: no runtime table privileges at all.

-- Draft chart accounts may be edited; approved charts are frozen.
CREATE FUNCTION app.chart_accounts_draft_only() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE s text; r app.chart_accounts;
BEGIN
  r := coalesce(NEW, OLD);
  SELECT status INTO s FROM app.chart_versions WHERE tenant_id = r.tenant_id AND company_id = r.company_id AND id = r.chart_version_id;
  IF s IS DISTINCT FROM 'DRAFT' THEN RAISE EXCEPTION 'chart version is not a draft' USING ERRCODE = 'insufficient_privilege'; END IF;
  RETURN coalesce(NEW, OLD);
END $$;
CREATE POLICY chart_versions_owner ON app.chart_versions TO invoiceos_owner USING (true);
CREATE TRIGGER chart_accounts_draft_only BEFORE INSERT OR UPDATE OR DELETE ON app.chart_accounts FOR EACH ROW EXECUTE FUNCTION app.chart_accounts_draft_only();

-- ---------------------------------------------------------------------------------------------
-- Identity entry points (SECURITY DEFINER: run before a tenant context exists)
-- ---------------------------------------------------------------------------------------------
CREATE FUNCTION app.upsert_user(p_issuer text, p_subject text, p_email text, p_name text)
RETURNS TABLE (user_id uuid, disabled boolean) LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
BEGIN
  RETURN QUERY
  INSERT INTO app.users AS u (oidc_issuer, oidc_subject, email, display_name)
  VALUES (p_issuer, p_subject, p_email, p_name)
  ON CONFLICT (oidc_issuer, oidc_subject) DO UPDATE SET email = excluded.email, display_name = excluded.display_name
  RETURNING u.id, u.disabled_at IS NOT NULL;
END $$;

CREATE FUNCTION app.user_offices(p_user uuid)
RETURNS TABLE (tenant_id uuid, office_name text, role text, is_demo boolean, kill_switch boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT o.id, o.name, m.role, o.is_demo, o.kill_switch
  FROM app.memberships m JOIN app.offices o ON o.id = m.tenant_id JOIN app.users u ON u.id = m.user_id
  WHERE m.user_id = p_user AND m.status = 'ACTIVE' AND u.disabled_at IS NULL
  ORDER BY o.name, o.id
$$;

-- Fresh on every request (revocation takes effect on the next request). Zero rows = no access.
CREATE FUNCTION app.principal_context(p_user uuid, p_tenant uuid)
RETURNS TABLE (role text, office_kill_switch boolean, company_id uuid, permissions bigint, company_kill_switch boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT m.role, o.kill_switch, g.company_id, g.permissions & app.role_company_ceiling(m.role), c.kill_switch
  FROM app.memberships m
  JOIN app.offices o ON o.id = m.tenant_id
  JOIN app.users u ON u.id = m.user_id AND u.disabled_at IS NULL
  LEFT JOIN app.company_grants g ON g.tenant_id = m.tenant_id AND g.user_id = m.user_id AND g.revoked_at IS NULL
  LEFT JOIN app.companies c ON c.tenant_id = g.tenant_id AND c.id = g.company_id
  WHERE m.user_id = p_user AND m.tenant_id = p_tenant AND m.status = 'ACTIVE'
    AND (g.company_id IS NULL OR c.archived_at IS NULL)
$$;

-- p_office is generated by the caller so the tenant data key can be wrapped with the office id as encryption context.
CREATE FUNCTION app.create_office(p_office uuid, p_user uuid, p_name text, p_nip text, p_is_demo boolean, p_plan text, p_trial_days integer,
                                  p_wrapped_key bytea, p_master_key_ref text)
RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE v_office uuid := p_office;
BEGIN
  IF p_trial_days NOT BETWEEN 0 AND 60 THEN RAISE EXCEPTION 'trial days out of range'; END IF;
  INSERT INTO app.offices (id, name, nip, is_demo, created_by) VALUES (v_office, p_name, p_nip, p_is_demo, p_user);
  INSERT INTO app.memberships (tenant_id, user_id, role, created_by) VALUES (v_office, p_user, 'Owner', p_user);
  INSERT INTO app.tenant_keys (tenant_id, wrapped_key, master_key_ref) VALUES (v_office, p_wrapped_key, p_master_key_ref);
  INSERT INTO app.subscriptions (tenant_id, plan_code, status, trial_ends_at, provider)
    VALUES (v_office, p_plan, 'Trialing', now() + make_interval(days => p_trial_days), CASE WHEN p_is_demo THEN 'DEMO' ELSE 'NONE' END);
  INSERT INTO app.onboarding_steps (tenant_id, step, completed_by) VALUES (v_office, 'office', p_user);
  PERFORM set_config('app.tenant_id', v_office::text, true);
  PERFORM set_config('app.user_id', p_user::text, true);
  INSERT INTO app.audit_log (tenant_id, actor_user_id, actor_kind, action, object_type, object_id, details, prev_hash, hash)
    VALUES (v_office, p_user, 'user', 'office.created', 'office', v_office::text, jsonb_build_object('demo', p_is_demo, 'plan', p_plan), '\x', '\x');
  INSERT INTO app.telemetry_daily (day, metric, count) VALUES (current_date, 'office_created', 1)
    ON CONFLICT (day, metric) DO UPDATE SET count = app.telemetry_daily.count + 1;
  RETURN v_office;
END $$;

CREATE FUNCTION app.accept_invitation(p_token_sha256 bytea, p_user uuid)
RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE inv app.invitations; g jsonb; existing text;
BEGIN
  SELECT * INTO inv FROM app.invitations WHERE token_sha256 = p_token_sha256 FOR UPDATE;
  IF inv.id IS NULL OR inv.accepted_at IS NOT NULL OR inv.revoked_at IS NOT NULL OR inv.expires_at < now() THEN
    RAISE EXCEPTION 'INVITATION_INVALID' USING ERRCODE = 'invalid_authorization_specification';
  END IF;
  SELECT status INTO existing FROM app.memberships WHERE tenant_id = inv.tenant_id AND user_id = p_user;
  IF existing = 'ACTIVE' THEN RAISE EXCEPTION 'INVITATION_ALREADY_MEMBER' USING ERRCODE = 'unique_violation'; END IF;
  IF existing = 'REVOKED' THEN
    -- Re-admission after revocation happens only through an explicit invitation (history stays in the audit log).
    PERFORM set_config('app.readmission', 'on', true);
    UPDATE app.memberships SET status = 'ACTIVE', role = inv.role, revoked_at = NULL, revoked_by = NULL, created_by = inv.created_by, created_at = now()
     WHERE tenant_id = inv.tenant_id AND user_id = p_user;
    PERFORM set_config('app.readmission', '', true);
  ELSE
    INSERT INTO app.memberships (tenant_id, user_id, role, created_by) VALUES (inv.tenant_id, p_user, inv.role, inv.created_by);
  END IF;
  FOR g IN SELECT * FROM jsonb_array_elements(inv.company_grants) LOOP
    INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by)
    VALUES (inv.tenant_id, (g->>'companyId')::uuid, p_user, (g->>'permissions')::bigint, inv.created_by)
    ON CONFLICT (tenant_id, company_id, user_id) DO UPDATE SET permissions = excluded.permissions, granted_by = excluded.granted_by,
       granted_at = now(), revoked_at = NULL, revoked_by = NULL;
  END LOOP;
  UPDATE app.invitations SET accepted_at = now(), accepted_by = p_user WHERE tenant_id = inv.tenant_id AND id = inv.id;
  PERFORM set_config('app.tenant_id', inv.tenant_id::text, true);
  INSERT INTO app.audit_log (tenant_id, actor_user_id, actor_kind, action, object_type, object_id, details, prev_hash, hash)
    VALUES (inv.tenant_id, p_user, 'user', 'membership.invitation_accepted', 'invitation', inv.id::text, jsonb_build_object('role', inv.role), '\x', '\x');
  RETURN inv.tenant_id;
END $$;

-- ---------------------------------------------------------------------------------------------
-- Jobs: claim (lease + fencing + fairness), heartbeat, complete, fail, fence assertion, kill-switch cancel.
-- ---------------------------------------------------------------------------------------------
CREATE FUNCTION app.claim_jobs(p_worker text, p_kinds text[], p_max integer)
RETURNS SETOF app.jobs LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
BEGIN
  IF p_max NOT BETWEEN 1 AND 100 THEN RAISE EXCEPTION 'p_max out of range'; END IF;
  -- Expired leases go back to the queue (or die when attempts are exhausted). Rows locked by a committing worker are skipped.
  UPDATE app.jobs j SET
      status = CASE WHEN j.attempts >= j.max_attempts THEN 'DEAD' ELSE 'QUEUED' END,
      lease_owner = NULL, lease_expires_at = NULL, last_error_code = 'LEASE_EXPIRED', run_after = now(),
      finished_at = CASE WHEN j.attempts >= j.max_attempts THEN now() END
   WHERE j.id IN (SELECT x.id FROM app.jobs x WHERE x.status = 'RUNNING' AND x.lease_expires_at < now() FOR UPDATE SKIP LOCKED);

  RETURN QUERY
  WITH window_jobs AS (
    SELECT j.id, j.tenant_id, j.company_id, j.kind, j.priority, j.run_after
      FROM app.jobs j
     WHERE j.status = 'QUEUED' AND j.run_after <= now() AND (p_kinds IS NULL OR j.kind = ANY (p_kinds))
     ORDER BY j.run_after
     LIMIT 5000
  ), eligible AS (
    SELECT w.*, coalesce(w.company_id, w.tenant_id) AS ckey,
           row_number() OVER (PARTITION BY w.tenant_id, coalesce(w.company_id, w.tenant_id) ORDER BY w.priority DESC, w.run_after, w.id) AS rn_company,
           row_number() OVER (PARTITION BY w.tenant_id, w.company_id, w.kind ORDER BY w.priority DESC, w.run_after, w.id) AS rn_kind,
           l.max_per_company,
           (SELECT count(*) FROM app.jobs r WHERE r.status = 'RUNNING' AND r.kind = w.kind AND r.tenant_id = w.tenant_id
               AND r.company_id IS NOT DISTINCT FROM w.company_id) AS running_same_kind
      FROM window_jobs w
      JOIN app.offices o ON o.id = w.tenant_id AND NOT o.kill_switch
      LEFT JOIN app.companies c ON c.tenant_id = w.tenant_id AND c.id = w.company_id
      LEFT JOIN app.job_kind_limits l ON l.kind = w.kind
     WHERE w.company_id IS NULL OR (c.id IS NOT NULL AND NOT c.kill_switch AND c.archived_at IS NULL)
  ), fair AS (
    SELECT e.id
      FROM eligible e LEFT JOIN app.job_fairness f ON f.tenant_id = e.tenant_id AND f.company_key = e.ckey
     WHERE e.max_per_company IS NULL OR e.rn_kind <= e.max_per_company - e.running_same_kind
     ORDER BY e.rn_company, coalesce(f.last_claimed_at, '-infinity'::timestamptz), e.priority DESC, e.run_after, e.id
     LIMIT p_max
  ), locked AS (
    SELECT j.id FROM app.jobs j WHERE j.id IN (SELECT fair.id FROM fair) AND j.status = 'QUEUED' FOR UPDATE SKIP LOCKED
  ), claimed AS (
    UPDATE app.jobs j SET status = 'RUNNING', attempts = j.attempts + 1, lease_owner = p_worker,
           lease_expires_at = now() + make_interval(secs => coalesce((SELECT l.lease_seconds FROM app.job_kind_limits l WHERE l.kind = j.kind), 300)),
           fencing_token = j.fencing_token + 1, started_at = now(), last_error_code = NULL
      FROM locked WHERE j.id = locked.id
    RETURNING j.*
  ), fairness AS (
    INSERT INTO app.job_fairness (tenant_id, company_key, last_claimed_at)
    SELECT DISTINCT c.tenant_id, coalesce(c.company_id, c.tenant_id), now() FROM claimed c
    ON CONFLICT (tenant_id, company_key) DO UPDATE SET last_claimed_at = excluded.last_claimed_at
  )
  SELECT * FROM claimed;
END $$;

CREATE FUNCTION app.job_heartbeat(p_id uuid, p_token bigint, p_seconds integer)
RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  WITH u AS (
    UPDATE app.jobs SET lease_expires_at = now() + make_interval(secs => least(greatest(p_seconds, 10), 3600))
     WHERE id = p_id AND fencing_token = p_token AND status = 'RUNNING' AND lease_expires_at > now()
    RETURNING 1)
  SELECT EXISTS (SELECT 1 FROM u)
$$;

CREATE FUNCTION app.job_complete(p_id uuid, p_token bigint, p_result jsonb)
RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  WITH u AS (
    UPDATE app.jobs SET status = 'SUCCEEDED', lease_owner = NULL, lease_expires_at = NULL, finished_at = now(), result = p_result
     WHERE id = p_id AND fencing_token = p_token AND status = 'RUNNING'
    RETURNING 1)
  SELECT EXISTS (SELECT 1 FROM u)
$$;

CREATE FUNCTION app.job_fail(p_id uuid, p_token bigint, p_error text, p_retry_after_seconds integer, p_permanent boolean)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE j app.jobs; new_status text;
BEGIN
  SELECT * INTO j FROM app.jobs WHERE id = p_id AND fencing_token = p_token AND status = 'RUNNING' FOR UPDATE;
  IF j.id IS NULL THEN RETURN 'STALE'; END IF;
  new_status := CASE WHEN p_permanent THEN 'FAILED' WHEN j.attempts >= j.max_attempts THEN 'DEAD' ELSE 'QUEUED' END;
  UPDATE app.jobs SET status = new_status, lease_owner = NULL, lease_expires_at = NULL, last_error_code = left(p_error, 100),
         run_after = now() + make_interval(secs => greatest(coalesce(p_retry_after_seconds, 0), 0)),
         finished_at = CASE WHEN new_status IN ('FAILED','DEAD') THEN now() END
   WHERE id = p_id;
  RETURN new_status;
END $$;

-- Called inside the tenant transaction that persists a job's results. Locks the job row until commit, so the lease cannot be
-- reclaimed between the check and the commit, and re-checks kill switches and connection revocation epoch.
CREATE FUNCTION app.job_assert_fence(p_id uuid, p_token bigint)
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE j app.jobs; killed boolean; conn_ok boolean;
BEGIN
  SELECT * INTO j FROM app.jobs WHERE id = p_id FOR UPDATE;
  IF j.id IS NULL OR j.tenant_id IS DISTINCT FROM app.tenant_id() THEN
    RAISE EXCEPTION 'JOB_FENCE_MISMATCH' USING ERRCODE = 'serialization_failure';
  END IF;
  IF j.fencing_token <> p_token OR j.status <> 'RUNNING' OR j.lease_expires_at <= now() THEN
    RAISE EXCEPTION 'JOB_FENCE_LOST' USING ERRCODE = 'serialization_failure';
  END IF;
  SELECT o.kill_switch OR coalesce(c.kill_switch, false) INTO killed
    FROM app.offices o LEFT JOIN app.companies c ON c.tenant_id = o.id AND c.id = j.company_id WHERE o.id = j.tenant_id;
  IF killed THEN RAISE EXCEPTION 'KILL_SWITCH_ACTIVE' USING ERRCODE = 'insufficient_privilege'; END IF;
  IF j.connection_id IS NOT NULL THEN
    SELECT (status = 'ACTIVE' AND revocation_epoch = j.connection_epoch AND (expires_at IS NULL OR expires_at > now())) INTO conn_ok
      FROM app.connections WHERE tenant_id = j.tenant_id AND company_id = j.company_id AND id = j.connection_id;
    IF NOT coalesce(conn_ok, false) THEN RAISE EXCEPTION 'CONNECTION_REVOKED' USING ERRCODE = 'insufficient_privilege'; END IF;
  END IF;
  IF j.requested_by IS NOT NULL AND j.company_id IS NOT NULL AND NOT EXISTS (
       SELECT 1 FROM app.memberships m JOIN app.company_grants g ON g.tenant_id = m.tenant_id AND g.user_id = m.user_id
        WHERE m.tenant_id = j.tenant_id AND m.user_id = j.requested_by AND m.status = 'ACTIVE'
          AND g.company_id = j.company_id AND g.revoked_at IS NULL) THEN
    RAISE EXCEPTION 'REQUESTER_REVOKED' USING ERRCODE = 'insufficient_privilege';
  END IF;
END $$;

-- Kill switch / revocation: cancel queued work for the company in the caller's tenant.
CREATE FUNCTION app.cancel_company_jobs(p_company uuid, p_reason text)
RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE n integer;
BEGIN
  UPDATE app.jobs SET status = 'CANCELLED', last_error_code = left(p_reason, 100), finished_at = now()
   WHERE tenant_id = app.tenant_id() AND company_id = p_company AND status = 'QUEUED';
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;

CREATE FUNCTION app.cancel_connection_jobs(p_company uuid, p_connection uuid, p_reason text)
RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE n integer;
BEGIN
  UPDATE app.jobs SET status = 'CANCELLED', last_error_code = left(p_reason, 100), finished_at = now()
   WHERE tenant_id = app.tenant_id() AND company_id = p_company AND connection_id = p_connection AND status = 'QUEUED';
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;

-- Operational view for the worker health endpoint (counts only).
CREATE FUNCTION app.job_stats()
RETURNS TABLE (status text, kind text, n bigint, oldest timestamptz) LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$ SELECT status, kind, count(*), min(created_at) FROM app.jobs WHERE status IN ('QUEUED','RUNNING','DEAD') GROUP BY status, kind $$;

GRANT EXECUTE ON FUNCTION app.upsert_user(text, text, text, text), app.user_offices(uuid), app.principal_context(uuid, uuid),
  app.create_office(uuid, uuid, text, text, boolean, text, integer, bytea, text), app.accept_invitation(bytea, uuid),
  app.cancel_company_jobs(uuid, text), app.cancel_connection_jobs(uuid, uuid, text)
  TO invoiceos_app;
GRANT EXECUTE ON FUNCTION app.claim_jobs(text, text[], integer), app.job_heartbeat(uuid, bigint, integer),
  app.job_complete(uuid, bigint, jsonb), app.job_fail(uuid, bigint, text, integer, boolean), app.job_assert_fence(uuid, bigint),
  app.job_stats(), app.principal_context(uuid, uuid), app.cancel_company_jobs(uuid, text)
  TO invoiceos_worker;

-- ---------------------------------------------------------------------------------------------
-- Gateways: the only principals that can store/read KSeF credential ciphertext. Every read re-checks connection state,
-- revocation epoch, expiry and kill switches. Ciphertext is encrypted with a gateway-held key the database never sees.
-- ---------------------------------------------------------------------------------------------
CREATE FUNCTION app.gateway_connection_state(p_tenant uuid, p_company uuid, p_connection uuid, p_purpose text, p_expected_epoch integer)
RETURNS TABLE (ok boolean, reason text, environment text, context_nip text, auth_method text)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE c app.connections; office_killed boolean; company_killed boolean;
BEGIN
  SELECT * INTO c FROM app.connections WHERE tenant_id = p_tenant AND company_id = p_company AND id = p_connection;
  IF c.id IS NULL THEN RETURN QUERY SELECT false, 'CONNECTION_NOT_FOUND', NULL::text, NULL::text, NULL::text; RETURN; END IF;
  IF c.kind <> p_purpose THEN RETURN QUERY SELECT false, 'CONNECTION_PURPOSE_MISMATCH', c.environment, NULL::text, NULL::text; RETURN; END IF;
  SELECT o.kill_switch, co.kill_switch INTO office_killed, company_killed FROM app.offices o JOIN app.companies co ON co.tenant_id = o.id
   WHERE o.id = p_tenant AND co.id = p_company;
  IF office_killed OR company_killed THEN RETURN QUERY SELECT false, 'KILL_SWITCH_ACTIVE', c.environment, NULL::text, NULL::text; RETURN; END IF;
  IF c.status <> 'ACTIVE' THEN RETURN QUERY SELECT false, 'CONNECTION_' || c.status, c.environment, NULL::text, NULL::text; RETURN; END IF;
  IF c.revocation_epoch <> p_expected_epoch THEN RETURN QUERY SELECT false, 'CONNECTION_EPOCH_CHANGED', c.environment, NULL::text, NULL::text; RETURN; END IF;
  IF c.expires_at IS NOT NULL AND c.expires_at <= now() THEN RETURN QUERY SELECT false, 'CONNECTION_EXPIRED', c.environment, NULL::text, NULL::text; RETURN; END IF;
  RETURN QUERY SELECT true, 'OK', c.environment, c.context_nip, c.auth_method;
END $$;

CREATE FUNCTION app.gateway_get_credential(p_tenant uuid, p_company uuid, p_connection uuid, p_purpose text, p_expected_epoch integer)
RETURNS TABLE (key_ref text, ciphertext bytea) LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE st record;
BEGIN
  SELECT * INTO st FROM app.gateway_connection_state(p_tenant, p_company, p_connection, p_purpose, p_expected_epoch);
  IF NOT st.ok THEN RAISE EXCEPTION '%', st.reason USING ERRCODE = 'insufficient_privilege'; END IF;
  RETURN QUERY SELECT s.key_ref, s.ciphertext FROM app.connection_secrets s
   WHERE s.tenant_id = p_tenant AND s.company_id = p_company AND s.connection_id = p_connection AND s.purpose = p_purpose;
END $$;

CREATE FUNCTION app.gateway_store_credential(p_tenant uuid, p_company uuid, p_connection uuid, p_purpose text, p_key_ref text, p_ciphertext bytea)
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE c app.connections;
BEGIN
  SELECT * INTO c FROM app.connections WHERE tenant_id = p_tenant AND company_id = p_company AND id = p_connection FOR UPDATE;
  IF c.id IS NULL OR c.kind <> p_purpose OR c.status NOT IN ('PENDING','ACTIVE') THEN
    RAISE EXCEPTION 'CONNECTION_NOT_WRITABLE' USING ERRCODE = 'insufficient_privilege';
  END IF;
  INSERT INTO app.connection_secrets (tenant_id, company_id, connection_id, purpose, key_ref, ciphertext)
  VALUES (p_tenant, p_company, p_connection, p_purpose, p_key_ref, p_ciphertext)
  ON CONFLICT (tenant_id, company_id, connection_id) DO UPDATE SET key_ref = excluded.key_ref, ciphertext = excluded.ciphertext, created_at = now();
END $$;

-- Write gateway independent check before any send: approved version + hash, single open attempt in Submitting state for this
-- fencing token, connection state, and the production gate (customer grant + release flag).
CREATE FUNCTION app.gateway_check_submission(p_tenant uuid, p_company uuid, p_invoice uuid, p_attempt uuid, p_xml_sha256 text,
                                             p_connection uuid, p_expected_epoch integer, p_fencing_token bigint, p_release_allows_prod boolean)
RETURNS TABLE (ok boolean, reason text, environment text)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE st record; a app.submission_attempts; appr app.invoice_approvals; s app.company_settings;
BEGIN
  SELECT * INTO st FROM app.gateway_connection_state(p_tenant, p_company, p_connection, 'KSEF_WRITE', p_expected_epoch);
  IF NOT st.ok THEN RETURN QUERY SELECT false, st.reason, st.environment; RETURN; END IF;
  SELECT * INTO a FROM app.submission_attempts WHERE tenant_id = p_tenant AND company_id = p_company AND id = p_attempt;
  IF a.id IS NULL OR a.invoice_id <> p_invoice OR a.state <> 'Submitting' THEN
    RETURN QUERY SELECT false, 'ATTEMPT_NOT_SUBMITTING', st.environment; RETURN; END IF;
  IF a.fencing_token IS DISTINCT FROM p_fencing_token THEN RETURN QUERY SELECT false, 'ATTEMPT_FENCE_MISMATCH', st.environment; RETURN; END IF;
  IF a.xml_sha256 <> p_xml_sha256 THEN RETURN QUERY SELECT false, 'XML_HASH_MISMATCH', st.environment; RETURN; END IF;
  SELECT * INTO appr FROM app.invoice_approvals WHERE tenant_id = p_tenant AND company_id = p_company AND invoice_id = p_invoice AND invalidated_at IS NULL;
  IF appr.id IS NULL OR appr.version <> a.version OR appr.xml_sha256 <> p_xml_sha256 THEN
    RETURN QUERY SELECT false, 'APPROVAL_STALE_OR_MISSING', st.environment; RETURN; END IF;
  IF st.environment = 'PROD' THEN
    SELECT * INTO s FROM app.company_settings WHERE tenant_id = p_tenant AND company_id = p_company;
    IF NOT coalesce(p_release_allows_prod, false) THEN RETURN QUERY SELECT false, 'PRODUCTION_SENDS_DISABLED_BY_RELEASE', st.environment; RETURN; END IF;
    IF s.tenant_id IS NULL OR NOT s.production_sends_enabled THEN RETURN QUERY SELECT false, 'PRODUCTION_SENDS_NOT_GRANTED', st.environment; RETURN; END IF;
  END IF;
  RETURN QUERY SELECT true, 'OK', st.environment;
END $$;

GRANT EXECUTE ON FUNCTION app.gateway_connection_state(uuid, uuid, uuid, text, integer) TO invoiceos_gw_read, invoiceos_gw_write;
GRANT EXECUTE ON FUNCTION app.gateway_get_credential(uuid, uuid, uuid, text, integer), app.gateway_store_credential(uuid, uuid, uuid, text, text, bytea)
  TO invoiceos_gw_read, invoiceos_gw_write;
GRANT EXECUTE ON FUNCTION app.gateway_check_submission(uuid, uuid, uuid, uuid, text, uuid, integer, bigint, boolean) TO invoiceos_gw_write;

INSERT INTO app.job_kind_limits (kind, max_per_company, lease_seconds) VALUES
  ('ksef.sync', 1, 600),
  ('ksef.submit', 1, 300),
  ('ksef.reconcile_submission', 1, 300),
  ('recon.run', 1, 900),
  ('import.erp', 2, 1800),
  ('import.xml', 2, 900),
  ('import.bank', 2, 900),
  ('import.orders', 1, 900),
  ('rules.simulate', 1, 1800),
  ('rules.apply', 1, 1800),
  ('billing.recurring', 1, 600),
  ('export.data', 2, 1800);
