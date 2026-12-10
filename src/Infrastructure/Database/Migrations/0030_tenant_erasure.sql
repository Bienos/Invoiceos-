-- End-of-contract erasure of an office (privacy gaps R-1, R-2 for whole tenants, R-3 crypto-shredding).
--
-- Flow (operators run `InvoiceOS.Migrator erasure-*` as invoiceos_owner; the worker executes):
--   propose (PENDING) -> approve by a DIFFERENT operator (APPROVED) | reject | cancel (before execution).
--   Approval freezes the office at once: office kill switch on (no sync, no writes), every membership revoked, queued jobs
--   cancelled. Nothing is deleted yet.
--   The worker executes an APPROVED request only when Platform:Retention:TenantErasureGraceDays is configured (no default: the
--   feature is disabled until the period is decided with legal counsel) and that many days have passed since approval:
--     1. it deletes every blob of the office (idempotent; a crash repeats it),
--     2. app.execute_tenant_erasure deletes, in one transaction, every row of the office in every table with a tenant_id
--        (originals, invoices, audit log, anchors, keys: the wrapped tenant data keys go with it, so any blob copy left in a
--        backup is unreadable), then the office row, then users left with no membership anywhere,
--     3. the request keeps only ids, operator names, timestamps and per-table row counts (no personal data).
--   Anything under legal hold (documents or objects) blocks the erasure (status BLOCKED_LEGAL_HOLD).
-- The immutability triggers allow these deletes only to the owner role inside app.execute_tenant_erasure (transaction-local
-- marker checked together with current_user); runtime roles still cannot delete anything.
-- Not covered: identities at the OIDC provider, backups/PITR copies (expire by their own retention), external audit anchors
-- (hashes only; they expire with their Object Lock retention).

CREATE TABLE app.tenant_erasures (
  id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id     uuid NOT NULL,              -- no FK: the office row is deleted by the erasure itself
  reason        text NOT NULL CHECK (reason IN ('CONTRACT_ENDED', 'CUSTOMER_REQUEST')),
  ticket        text NOT NULL CHECK (ticket ~ '^[A-Za-z0-9._:/#-]{3,100}$'),
  status        text NOT NULL DEFAULT 'PENDING'
                CHECK (status IN ('PENDING', 'APPROVED', 'REJECTED', 'CANCELLED', 'BLOCKED_LEGAL_HOLD', 'EXECUTED')),
  proposed_by   text NOT NULL CHECK (length(proposed_by) BETWEEN 3 AND 100),
  proposed_at   timestamptz NOT NULL DEFAULT now(),
  decided_by    text CHECK (length(decided_by) BETWEEN 3 AND 100),
  decided_at    timestamptz,
  blobs_erased  bigint,
  rows_erased   jsonb,
  executed_at   timestamptz,
  CONSTRAINT tenant_erasure_four_eyes CHECK (decided_by IS NULL OR lower(trim(decided_by)) <> lower(trim(proposed_by)))
);
CREATE UNIQUE INDEX tenant_erasures_one_open ON app.tenant_erasures (tenant_id) WHERE status IN ('PENDING', 'APPROVED', 'BLOCKED_LEGAL_HOLD');
CREATE UNIQUE INDEX tenant_erasures_one_executed ON app.tenant_erasures (tenant_id) WHERE status = 'EXECUTED';
ALTER TABLE app.tenant_erasures ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.tenant_erasures FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_erasures_owner ON app.tenant_erasures TO invoiceos_owner USING (true) WITH CHECK (true);
REVOKE ALL ON app.tenant_erasures FROM PUBLIC;

-- True only inside app.execute_tenant_erasure for that tenant: the marker is transaction-local and honoured only for the owner role.
CREATE FUNCTION app.erasing_tenant(p_tenant uuid) RETURNS boolean LANGUAGE sql STABLE
AS $$ SELECT current_user = 'invoiceos_owner' AND p_tenant IS NOT NULL
             AND coalesce(current_setting('app.erasing_tenant', true), '') = p_tenant::text $$;

CREATE OR REPLACE FUNCTION app.reject_mutation() RETURNS trigger LANGUAGE plpgsql
AS $$
BEGIN
  IF TG_OP = 'DELETE' AND TG_LEVEL = 'ROW' THEN
    IF app.erasing_tenant(OLD.tenant_id) THEN RETURN OLD; END IF;
  END IF;
  RAISE EXCEPTION 'append-only table %: % rejected', TG_TABLE_NAME, TG_OP USING ERRCODE = 'insufficient_privilege';
END $$;

CREATE OR REPLACE FUNCTION app.documents_immutable() RETURNS trigger LANGUAGE plpgsql
AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    IF app.erasing_tenant(OLD.tenant_id) THEN RETURN OLD; END IF;
    RAISE EXCEPTION 'documents are immutable; deletion only via retention procedure' USING ERRCODE = 'insufficient_privilege';
  END IF;
  -- invoice_number_lc is a stored generated column: it is not yet computed in NEW inside a BEFORE trigger (it is derived from
  -- invoice_number, which is compared). Without this exclusion setting legal_hold always failed.
  IF (to_jsonb(NEW) - 'legal_hold' - 'invoice_number_lc') IS DISTINCT FROM (to_jsonb(OLD) - 'legal_hold' - 'invoice_number_lc') THEN
    RAISE EXCEPTION 'documents are immutable (only legal_hold may change)' USING ERRCODE = 'insufficient_privilege';
  END IF;
  RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION app.objects_immutable() RETURNS trigger LANGUAGE plpgsql
AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    IF app.erasing_tenant(OLD.tenant_id) THEN RETURN OLD; END IF;
    RAISE EXCEPTION 'objects are immutable; deletion only via retention procedure' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF (to_jsonb(NEW) - 'legal_hold' - 'retention_until') IS DISTINCT FROM (to_jsonb(OLD) - 'legal_hold' - 'retention_until') THEN
    RAISE EXCEPTION 'objects are immutable' USING ERRCODE = 'insufficient_privilege';
  END IF;
  RETURN NEW;
END $$;

-- FORCE RLS applies to the owner too: each tenant table gets a policy that lets the owner see and delete only the rows of the
-- tenant being erased (and only inside the erasure function).
DO $policies$
DECLARE t text;
BEGIN
  FOR t IN
    SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname = 'app' AND c.relkind = 'r' AND c.relrowsecurity
      AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'tenant_id' AND NOT a.attisdropped)
  LOOP
    EXECUTE format('CREATE POLICY %I ON app.%I FOR ALL TO invoiceos_owner USING (app.erasing_tenant(tenant_id))', t || '_erasure', t);
  END LOOP;
END
$policies$;
CREATE POLICY offices_erasure ON app.offices FOR ALL TO invoiceos_owner USING (app.erasing_tenant(id));
CREATE POLICY users_erasure ON app.users FOR ALL TO invoiceos_owner USING (coalesce(current_setting('app.erasing_tenant', true), '') <> '');
CREATE POLICY user_sessions_erasure ON app.user_sessions FOR ALL TO invoiceos_owner USING (coalesce(current_setting('app.erasing_tenant', true), '') <> '');

-- Operator functions (owner only; invoked by the migrator CLI).
CREATE FUNCTION app.erasure_propose(p_tenant uuid, p_reason text, p_ticket text, p_operator text)
RETURNS uuid LANGUAGE plpgsql SET search_path = pg_catalog, app
AS $$
DECLARE v_id uuid;
BEGIN
  IF NOT EXISTS (SELECT 1 FROM app.offices WHERE id = p_tenant) THEN RAISE EXCEPTION 'ERASURE_OFFICE_NOT_FOUND' USING ERRCODE = 'no_data_found'; END IF;
  INSERT INTO app.tenant_erasures (tenant_id, reason, ticket, proposed_by) VALUES (p_tenant, p_reason, p_ticket, p_operator) RETURNING id INTO v_id;
  RETURN v_id;
END $$;

CREATE FUNCTION app.erasure_decide(p_id uuid, p_operator text, p_approve boolean)
RETURNS text LANGUAGE plpgsql SET search_path = pg_catalog, app
AS $$
DECLARE r app.tenant_erasures;
BEGIN
  SELECT * INTO r FROM app.tenant_erasures WHERE id = p_id FOR UPDATE;
  IF r.id IS NULL THEN RAISE EXCEPTION 'ERASURE_NOT_FOUND' USING ERRCODE = 'no_data_found'; END IF;
  IF r.status <> 'PENDING' THEN RAISE EXCEPTION 'ERASURE_NOT_PENDING: %', r.status USING ERRCODE = 'check_violation'; END IF;
  IF lower(trim(p_operator)) = lower(trim(r.proposed_by)) THEN
    RAISE EXCEPTION 'ERASURE_FOUR_EYES: the proposing operator cannot decide' USING ERRCODE = 'insufficient_privilege';
  END IF;
  UPDATE app.tenant_erasures SET status = CASE WHEN p_approve THEN 'APPROVED' ELSE 'REJECTED' END, decided_by = p_operator, decided_at = now()
   WHERE id = p_id;
  IF p_approve THEN
    -- Freeze: no sync, no writes, no access. Reversible by an operator until execution (erasure_cancel).
    PERFORM set_config('app.erasing_tenant', r.tenant_id::text, true);
    UPDATE app.offices SET kill_switch = true, kill_switch_reason = 'ERASURE_APPROVED', offboarding_requested_at = coalesce(offboarding_requested_at, now())
     WHERE id = r.tenant_id;
    UPDATE app.memberships SET status = 'REVOKED', revoked_at = now() WHERE tenant_id = r.tenant_id AND status <> 'REVOKED';
    UPDATE app.jobs SET status = 'CANCELLED', finished_at = now() WHERE tenant_id = r.tenant_id AND status IN ('QUEUED', 'RUNNING');
    PERFORM set_config('app.erasing_tenant', '', true);
  END IF;
  RETURN CASE WHEN p_approve THEN 'APPROVED' ELSE 'REJECTED' END;
END $$;

-- Cancels an open request. The office stays frozen (kill switch); memberships are not restored automatically: re-admission is a
-- deliberate act through invitations.
CREATE FUNCTION app.erasure_cancel(p_id uuid, p_operator text)
RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog, app
AS $$
BEGIN
  UPDATE app.tenant_erasures SET status = 'CANCELLED', decided_by = coalesce(decided_by, p_operator), decided_at = coalesce(decided_at, now())
   WHERE id = p_id AND status IN ('PENDING', 'APPROVED', 'BLOCKED_LEGAL_HOLD');
  IF NOT FOUND THEN RAISE EXCEPTION 'ERASURE_NOT_OPEN' USING ERRCODE = 'check_violation'; END IF;
END $$;

-- Worker: approved requests whose grace period has passed. A request with anything under legal hold is marked and skipped.
CREATE FUNCTION app.tenant_erasures_due(p_grace_days integer)
RETURNS TABLE (id uuid, tenant_id uuid)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE r record;
BEGIN
  IF p_grace_days IS NULL OR p_grace_days < 1 THEN RAISE EXCEPTION 'erasure grace period must be at least one day' USING ERRCODE = '22023'; END IF;
  FOR r IN SELECT e.id, e.tenant_id FROM app.tenant_erasures e
           WHERE e.status IN ('APPROVED', 'BLOCKED_LEGAL_HOLD') AND e.decided_at < now() - make_interval(days => p_grace_days)
           ORDER BY e.decided_at FOR UPDATE SKIP LOCKED LOOP
    PERFORM set_config('app.erasing_tenant', r.tenant_id::text, true);
    IF EXISTS (SELECT 1 FROM app.documents d WHERE d.tenant_id = r.tenant_id AND d.legal_hold)
       OR EXISTS (SELECT 1 FROM app.objects o WHERE o.tenant_id = r.tenant_id AND o.legal_hold) THEN
      UPDATE app.tenant_erasures SET status = 'BLOCKED_LEGAL_HOLD' WHERE tenant_erasures.id = r.id AND status <> 'BLOCKED_LEGAL_HOLD';
    ELSE
      UPDATE app.tenant_erasures SET status = 'APPROVED' WHERE tenant_erasures.id = r.id AND status = 'BLOCKED_LEGAL_HOLD';
      id := r.id; tenant_id := r.tenant_id;
      RETURN NEXT;
    END IF;
    PERFORM set_config('app.erasing_tenant', '', true);
  END LOOP;
END $$;

-- Worker: storage keys of the office's blobs (deleted before the rows).
CREATE FUNCTION app.tenant_erasure_objects(p_id uuid)
RETURNS TABLE (storage_key text)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE t uuid;
BEGIN
  SELECT e.tenant_id INTO t FROM app.tenant_erasures e WHERE e.id = p_id AND e.status = 'APPROVED';
  IF t IS NULL THEN RAISE EXCEPTION 'ERASURE_NOT_APPROVED' USING ERRCODE = 'check_violation'; END IF;
  RETURN QUERY SELECT o.storage_key FROM app.objects o WHERE o.tenant_id = t ORDER BY o.storage_key;
END $$;

-- Worker: deletes every row of the office after its blobs are gone. Tables are emptied in passes, each delete in a subtransaction
-- that is retried in the next pass while another table still references its rows, so new tables are covered without a hand-kept
-- order. Fails (and rolls back everything) if rows remain.
CREATE FUNCTION app.execute_tenant_erasure(p_id uuid, p_blobs_erased bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE
  r app.tenant_erasures;
  tables text[];
  remaining text[];
  t text;
  n bigint;
  counts jsonb := '{}'::jsonb;
  members uuid[];
  pass integer := 0;
  progress boolean;
BEGIN
  SELECT * INTO r FROM app.tenant_erasures WHERE id = p_id FOR UPDATE;
  IF r.id IS NULL OR r.status <> 'APPROVED' THEN RAISE EXCEPTION 'ERASURE_NOT_APPROVED' USING ERRCODE = 'check_violation'; END IF;
  PERFORM set_config('app.erasing_tenant', r.tenant_id::text, true);
  IF EXISTS (SELECT 1 FROM app.documents d WHERE d.tenant_id = r.tenant_id AND d.legal_hold)
     OR EXISTS (SELECT 1 FROM app.objects o WHERE o.tenant_id = r.tenant_id AND o.legal_hold) THEN
    RAISE EXCEPTION 'ERASURE_LEGAL_HOLD' USING ERRCODE = 'check_violation';
  END IF;

  SELECT coalesce(array_agg(DISTINCT m.user_id), '{}') INTO members FROM app.memberships m WHERE m.tenant_id = r.tenant_id;
  SELECT array_agg(c.relname ORDER BY c.relname) INTO tables
  FROM pg_class c JOIN pg_namespace ns ON ns.oid = c.relnamespace
  WHERE ns.nspname = 'app' AND c.relkind = 'r' AND c.relname NOT IN ('tenant_erasures')
    AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'tenant_id' AND NOT a.attisdropped);
  remaining := tables;
  WHILE array_length(remaining, 1) > 0 LOOP
    pass := pass + 1;
    IF pass > 100 THEN RAISE EXCEPTION 'ERASURE_INCOMPLETE: %', remaining; END IF;
    progress := false;
    FOREACH t IN ARRAY remaining LOOP
      BEGIN
        EXECUTE format('DELETE FROM app.%I WHERE tenant_id = $1', t) USING r.tenant_id;
        GET DIAGNOSTICS n = ROW_COUNT;
        IF n > 0 THEN counts := jsonb_set(counts, ARRAY[t], to_jsonb(coalesce((counts ->> t)::bigint, 0) + n)); END IF;
        remaining := array_remove(remaining, t);
        progress := true;
      EXCEPTION WHEN foreign_key_violation THEN
        NULL; -- still referenced; retried in the next pass
      END;
    END LOOP;
    IF NOT progress THEN RAISE EXCEPTION 'ERASURE_STUCK: %', remaining; END IF;
  END LOOP;

  DELETE FROM app.offices WHERE id = r.tenant_id;
  GET DIAGNOSTICS n = ROW_COUNT;
  counts := counts || jsonb_build_object('offices', n);

  -- Members of this office who now belong to no office (sessions first). A user still referenced elsewhere (e.g. as the creator
  -- of another office) is kept.
  n := 0;
  FOR t IN SELECT u.id::text FROM app.users u
           WHERE u.id = ANY (members) AND NOT EXISTS (SELECT 1 FROM app.memberships m WHERE m.user_id = u.id) LOOP
    BEGIN
      DELETE FROM app.user_sessions WHERE user_id = t::uuid;
      DELETE FROM app.users WHERE id = t::uuid;
      n := n + 1;
    EXCEPTION WHEN foreign_key_violation THEN
      NULL;
    END;
  END LOOP;
  counts := counts || jsonb_build_object('users', n);

  UPDATE app.tenant_erasures SET status = 'EXECUTED', executed_at = now(), blobs_erased = p_blobs_erased, rows_erased = counts WHERE id = p_id;
  PERFORM set_config('app.erasing_tenant', '', true);
  RETURN counts;
END $$;

REVOKE ALL ON FUNCTION app.erasure_propose(uuid, text, text, text), app.erasure_decide(uuid, text, boolean), app.erasure_cancel(uuid, text),
  app.tenant_erasures_due(integer), app.tenant_erasure_objects(uuid), app.execute_tenant_erasure(uuid, bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.tenant_erasures_due(integer), app.tenant_erasure_objects(uuid), app.execute_tenant_erasure(uuid, bigint)
  TO invoiceos_worker;

-- Offices erased by an executed request: their external audit anchors (hashes only) remain until their Object Lock retention ends
-- and are reported as erased by --verify-audit-anchors instead of as missing chain entries.
CREATE FUNCTION app.erased_tenants() RETURNS TABLE (tenant_id uuid)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$ SELECT e.tenant_id FROM app.tenant_erasures e WHERE e.status = 'EXECUTED' $$;
REVOKE ALL ON FUNCTION app.erased_tenants() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.erased_tenants() TO invoiceos_worker;
