-- 0008 connection lifecycle: revocation (status + epoch bump + credential destruction in one transaction).

CREATE FUNCTION app.revoke_connection(p_company uuid, p_connection uuid, p_reason text)
RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE n integer; epoch integer;
BEGIN
  IF app.tenant_id() IS NULL OR NOT (p_company = ANY (app.company_ids())) THEN
    RAISE EXCEPTION 'CONNECTION_NOT_FOUND' USING ERRCODE = 'insufficient_privilege';
  END IF;
  UPDATE app.connections SET status = 'REVOKED', status_reason = left(p_reason, 200), revoked_at = now(), revoked_by = app.user_id(),
         revocation_epoch = revocation_epoch + 1
   WHERE tenant_id = app.tenant_id() AND company_id = p_company AND id = p_connection AND status <> 'REVOKED'
  RETURNING revocation_epoch INTO epoch;
  GET DIAGNOSTICS n = ROW_COUNT;
  IF n = 0 THEN RAISE EXCEPTION 'CONNECTION_NOT_FOUND' USING ERRCODE = 'no_data_found'; END IF;
  DELETE FROM app.connection_secrets WHERE tenant_id = app.tenant_id() AND company_id = p_company AND connection_id = p_connection;
  UPDATE app.jobs SET status = 'CANCELLED', last_error_code = 'CONNECTION_REVOKED', finished_at = now()
   WHERE tenant_id = app.tenant_id() AND company_id = p_company AND connection_id = p_connection AND status = 'QUEUED';
  RETURN epoch;
END $$;

GRANT EXECUTE ON FUNCTION app.revoke_connection(uuid, uuid, text) TO invoiceos_app;
