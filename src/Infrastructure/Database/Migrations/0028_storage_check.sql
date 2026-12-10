-- Post-restore blob/DB consistency check (runbook §3, gap OPS-1). Read-only listing of object metadata for the worker's
-- --check-storage command: keyset-paginated over (tenant_id, company_id, id); erased blobs (app.object_erasures) are flagged so a
-- deliberately deleted export is not reported as missing. No contents, no keys.
CREATE FUNCTION app.objects_for_check(p_only_tenant uuid, p_tenant uuid, p_company uuid, p_id uuid, p_limit integer)
RETURNS TABLE (tenant_id uuid, company_id uuid, id uuid, storage_key text, erased boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT o.tenant_id, o.company_id, o.id, o.storage_key,
         EXISTS (SELECT 1 FROM app.object_erasures x WHERE x.tenant_id = o.tenant_id AND x.company_id = o.company_id AND x.object_id = o.id)
  FROM app.objects o
  WHERE (p_only_tenant IS NULL OR o.tenant_id = p_only_tenant)
    AND (p_tenant IS NULL OR (o.tenant_id, o.company_id, o.id) > (p_tenant, p_company, p_id))
  ORDER BY o.tenant_id, o.company_id, o.id
  LIMIT least(greatest(p_limit, 1), 5000)
$$;
REVOKE ALL ON FUNCTION app.objects_for_check(uuid, uuid, uuid, uuid, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.objects_for_check(uuid, uuid, uuid, uuid, integer) TO invoiceos_worker;
