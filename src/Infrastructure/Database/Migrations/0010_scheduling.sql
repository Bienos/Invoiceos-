-- 0010 scheduling: deferral without consuming attempts (polling external work), periodic producers for recurring billing and KSeF sync.

ALTER TABLE app.jobs ADD COLUMN deferrals integer NOT NULL DEFAULT 0;

-- Producers below run as SECURITY DEFINER across tenants; FORCEd tables need explicit owner policies.
CREATE POLICY recurring_schedules_owner ON app.recurring_schedules TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE POLICY data_exports_owner ON app.data_exports TO invoiceos_owner USING (true) WITH CHECK (true);

-- Re-queues a running job for later without counting it as a failed attempt (e.g. KSeF export still PROCESSING, minimum interval
-- between exports not yet elapsed). Bounded: a job deferred 1000 times is dead-lettered for investigation.
CREATE FUNCTION app.job_defer(p_id uuid, p_token bigint, p_reason text, p_seconds integer)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE j app.jobs;
BEGIN
  SELECT * INTO j FROM app.jobs WHERE id = p_id AND fencing_token = p_token AND status = 'RUNNING' FOR UPDATE;
  IF j.id IS NULL THEN RETURN 'STALE'; END IF;
  IF j.deferrals >= 1000 THEN
    UPDATE app.jobs SET status = 'DEAD', lease_owner = NULL, lease_expires_at = NULL, last_error_code = 'DEFERRAL_LIMIT', finished_at = now() WHERE id = p_id;
    RETURN 'DEAD';
  END IF;
  UPDATE app.jobs SET status = 'QUEUED', lease_owner = NULL, lease_expires_at = NULL, last_error_code = left(p_reason, 100),
         run_after = now() + make_interval(secs => least(greatest(coalesce(p_seconds, 1), 1), 86400)),
         deferrals = deferrals + 1, attempts = greatest(attempts - 1, 0)
   WHERE id = p_id;
  RETURN 'QUEUED';
END $$;

-- Daily producer: one billing.recurring job per company with active schedules (drafts only; never sends).
CREATE FUNCTION app.enqueue_due_recurring(p_day date)
RETURNS integer LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  WITH c AS (
    SELECT DISTINCT r.tenant_id, r.company_id
      FROM app.recurring_schedules r
      JOIN app.companies co ON co.tenant_id = r.tenant_id AND co.id = r.company_id AND NOT co.kill_switch AND co.archived_at IS NULL
      JOIN app.offices o ON o.id = r.tenant_id AND NOT o.kill_switch
     WHERE r.active AND r.start_date <= p_day AND (r.end_date IS NULL OR r.end_date >= p_day - 31)
  ), ins AS (
    INSERT INTO app.jobs (tenant_id, company_id, kind, payload, idempotency_key, priority, max_attempts)
    SELECT tenant_id, company_id, 'billing.recurring', '{}'::jsonb, 'recurring:' || company_id::text || ':' || p_day::text, 20, 3 FROM c
    ON CONFLICT (tenant_id, kind, idempotency_key) DO NOTHING
    RETURNING 1)
  SELECT count(*)::integer FROM ins
$$;

-- Periodic producer: incremental KSeF sync for every active read connection, both subject types, once per bucket.
CREATE FUNCTION app.enqueue_periodic_ksef_sync(p_bucket text)
RETURNS integer LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  WITH ins AS (
    INSERT INTO app.jobs (tenant_id, company_id, kind, payload, idempotency_key, priority, max_attempts, connection_id, connection_epoch)
    SELECT c.tenant_id, c.company_id, 'ksef.sync', jsonb_build_object('connectionId', c.id, 'subjectType', s.subject),
           'auto:' || replace(c.id::text, '-', '') || ':' || s.subject || ':' || p_bucket, 30, 10, c.id, c.revocation_epoch
      FROM app.connections c
      CROSS JOIN (VALUES ('Subject1'), ('Subject2')) AS s(subject)
      JOIN app.companies co ON co.tenant_id = c.tenant_id AND co.id = c.company_id AND NOT co.kill_switch AND co.archived_at IS NULL
      JOIN app.offices o ON o.id = c.tenant_id AND NOT o.kill_switch
     WHERE c.kind = 'KSEF_READ' AND c.status = 'ACTIVE' AND (c.expires_at IS NULL OR c.expires_at > now())
    ON CONFLICT (tenant_id, kind, idempotency_key) DO NOTHING
    RETURNING 1)
  SELECT count(*)::integer FROM ins
$$;

-- Expire data exports past retention (objects stay immutable; the export row stops being downloadable).
CREATE FUNCTION app.expire_data_exports()
RETURNS integer LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  WITH u AS (UPDATE app.data_exports SET status = 'EXPIRED' WHERE status = 'READY' AND expires_at < now() RETURNING 1)
  SELECT count(*)::integer FROM u
$$;

REVOKE ALL ON FUNCTION app.job_defer(uuid, bigint, text, integer), app.enqueue_due_recurring(date), app.enqueue_periodic_ksef_sync(text),
  app.expire_data_exports() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.job_defer(uuid, bigint, text, integer), app.enqueue_due_recurring(date), app.enqueue_periodic_ksef_sync(text),
  app.expire_data_exports() TO invoiceos_worker;
