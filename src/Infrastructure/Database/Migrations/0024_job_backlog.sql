-- Job backlog metric for the worker (logged every scheduler tick, alarmed on in CloudWatch). Counts only, no payloads or tenants.
-- Deferred jobs (run_after in the future) are not backlog: the age is measured from when a job became runnable.
CREATE FUNCTION app.job_backlog()
RETURNS TABLE (ready bigint, deferred bigint, running bigint, dead_24h bigint, oldest_ready_seconds bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT count(*) FILTER (WHERE status = 'QUEUED' AND run_after <= now()),
         count(*) FILTER (WHERE status = 'QUEUED' AND run_after > now()),
         count(*) FILTER (WHERE status = 'RUNNING'),
         count(*) FILTER (WHERE status = 'DEAD' AND finished_at > now() - interval '24 hours'),
         coalesce(extract(epoch FROM now() - min(run_after) FILTER (WHERE status = 'QUEUED' AND run_after <= now()))::bigint, 0)
  FROM app.jobs
  WHERE status IN ('QUEUED', 'RUNNING') OR (status = 'DEAD' AND finished_at > now() - interval '24 hours')
$$;
REVOKE ALL ON FUNCTION app.job_backlog() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.job_backlog() TO invoiceos_worker;
