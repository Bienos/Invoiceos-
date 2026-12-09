-- Retention maintenance run by the worker scheduler (privacy gaps R-4 and R-5, runbook OPS-6).
--
-- R-5: finished jobs were never removed. Only kinds whose idempotency key can never be re-submitted for a different effect
-- are purged (allowlist: re-running them is harmless or the key embeds a fresh id). Rows of financial-write kinds
-- (ksef.submit, ksef.reconcile_submission, rules.apply, billing.recurring) and any kind added later are kept: their
-- unique (tenant, kind, idempotency_key) row is part of the duplicate-issue protection until a legal retention period is set.
--
-- R-4: an expired data export kept its encrypted object in storage. The object row stays (objects are immutable and keep
-- the hash as evidence); the blob is deleted by the worker and the erasure is recorded in app.object_erasures.

CREATE FUNCTION app.purge_finished_jobs(p_days integer, p_limit integer)
RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE n integer;
BEGIN
  IF p_days < 7 THEN RAISE EXCEPTION 'job retention below 7 days refused'; END IF;
  IF p_limit NOT BETWEEN 1 AND 10000 THEN RAISE EXCEPTION 'purge batch out of range'; END IF;
  WITH victims AS (
    SELECT id FROM app.jobs
    WHERE status IN ('SUCCEEDED', 'FAILED', 'DEAD', 'CANCELLED')
      AND finished_at IS NOT NULL AND finished_at < now() - make_interval(days => p_days)
      AND kind IN ('ksef.sync', 'recon.run', 'export.data', 'ai.suggest',
                   'import.xml', 'import.erp', 'import.bank', 'import.orders', 'import.posting_confirmation')
    ORDER BY finished_at
    LIMIT p_limit
    FOR UPDATE SKIP LOCKED)
  DELETE FROM app.jobs j USING victims v WHERE j.id = v.id;
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;

CREATE TABLE app.object_erasures (
  tenant_id  uuid NOT NULL,
  company_id uuid NOT NULL,
  object_id  uuid NOT NULL,
  reason     text NOT NULL CHECK (reason IN ('EXPORT_EXPIRED')),
  erased_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, object_id),
  FOREIGN KEY (tenant_id, company_id, object_id) REFERENCES app.objects(tenant_id, company_id, id)
);
ALTER TABLE app.object_erasures ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.object_erasures FORCE ROW LEVEL SECURITY;
CREATE POLICY object_erasures_tenant ON app.object_erasures FOR SELECT USING (tenant_id = app.tenant_id());
CREATE POLICY object_erasures_owner ON app.object_erasures TO invoiceos_owner USING (true) WITH CHECK (true);
REVOKE ALL ON app.object_erasures FROM PUBLIC;
GRANT SELECT ON app.object_erasures TO invoiceos_app, invoiceos_worker;

-- The SECURITY DEFINER functions below run as the owner, which FORCE RLS on app.objects otherwise hides everything from.
-- Read-only: objects stay immutable (trigger) and no write path is added.
CREATE POLICY objects_owner_read ON app.objects FOR SELECT TO invoiceos_owner USING (true);

-- Blobs of expired exports still to erase (never under legal hold, never already erased).
CREATE FUNCTION app.expired_export_objects(p_limit integer)
RETURNS TABLE (tenant_id uuid, company_id uuid, object_id uuid, storage_key text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT o.tenant_id, o.company_id, o.id, o.storage_key
  FROM app.data_exports e
  JOIN app.objects o ON o.tenant_id = e.tenant_id AND o.company_id = e.company_id AND o.id = e.object_id
  WHERE e.status = 'EXPIRED' AND o.kind = 'EXPORT' AND NOT o.legal_hold
    AND NOT EXISTS (SELECT 1 FROM app.object_erasures x WHERE x.tenant_id = o.tenant_id AND x.company_id = o.company_id AND x.object_id = o.id)
  ORDER BY e.expires_at
  LIMIT least(greatest(p_limit, 1), 1000)
$$;

-- Records an erasure after the blob was deleted; re-checks the conditions so only an expired, unheld export object qualifies.
CREATE FUNCTION app.record_export_erasure(p_tenant uuid, p_company uuid, p_object uuid)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
BEGIN
  IF NOT EXISTS (
    SELECT 1 FROM app.data_exports e JOIN app.objects o ON o.tenant_id = e.tenant_id AND o.company_id = e.company_id AND o.id = e.object_id
    WHERE e.tenant_id = p_tenant AND e.company_id = p_company AND e.object_id = p_object
      AND e.status = 'EXPIRED' AND o.kind = 'EXPORT' AND NOT o.legal_hold) THEN
    RAISE EXCEPTION 'object is not an erasable expired export' USING ERRCODE = 'insufficient_privilege';
  END IF;
  INSERT INTO app.object_erasures (tenant_id, company_id, object_id, reason) VALUES (p_tenant, p_company, p_object, 'EXPORT_EXPIRED')
    ON CONFLICT DO NOTHING;
  RETURN FOUND;
END $$;

REVOKE ALL ON FUNCTION app.purge_finished_jobs(integer, integer), app.expired_export_objects(integer),
  app.record_export_erasure(uuid, uuid, uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.purge_finished_jobs(integer, integer), app.expired_export_objects(integer),
  app.record_export_erasure(uuid, uuid, uuid) TO invoiceos_worker;
