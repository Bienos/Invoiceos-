-- Key rotation (runbook §5.2/§5.3, gaps OPS-3 and OPS-4).
-- Tenant data-key rotation: the current ACTIVE key becomes DECRYPT_ONLY (existing objects keep their key_id and stay readable) and a
-- new ACTIVE key is inserted. Authorization (OfficeSecurityManage) is checked by the API; the function acts only on the caller's tenant.
CREATE FUNCTION app.rotate_tenant_key(p_wrapped bytea, p_master_ref text)
RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE v_tenant uuid := app.tenant_id(); v_old uuid; v_new uuid;
BEGIN
  IF v_tenant IS NULL OR app.user_id() IS NULL THEN RAISE EXCEPTION 'tenant user context required' USING ERRCODE = 'insufficient_privilege'; END IF;
  IF octet_length(p_wrapped) NOT BETWEEN 32 AND 4096 THEN RAISE EXCEPTION 'wrapped key size out of range'; END IF;
  SELECT key_id INTO v_old FROM app.tenant_keys WHERE tenant_id = v_tenant AND status = 'ACTIVE' FOR UPDATE;
  IF v_old IS NULL THEN RAISE EXCEPTION 'tenant has no active key'; END IF;
  UPDATE app.tenant_keys SET status = 'DECRYPT_ONLY', rotated_at = now() WHERE tenant_id = v_tenant AND key_id = v_old;
  INSERT INTO app.tenant_keys (tenant_id, wrapped_key, master_key_ref) VALUES (v_tenant, p_wrapped, p_master_ref) RETURNING key_id INTO v_new;
  RETURN v_new;
END $$;
REVOKE ALL ON FUNCTION app.rotate_tenant_key(bytea, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.rotate_tenant_key(bytea, text) TO invoiceos_app;

-- Master-key re-wrap: the worker unwraps under a retired master key reference and wraps again under the current one.
-- Compare-and-swap on the old reference; only the wrapping changes (same key_id, same data key, same status).
CREATE FUNCTION app.tenant_keys_for_rewrap(p_current_ref text, p_limit integer)
RETURNS TABLE (tenant_id uuid, key_id uuid, wrapped_key bytea, master_key_ref text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT k.tenant_id, k.key_id, k.wrapped_key, k.master_key_ref FROM app.tenant_keys k
  WHERE k.master_key_ref <> p_current_ref AND k.status <> 'DESTROYED'
  ORDER BY k.created_at LIMIT least(greatest(p_limit, 1), 1000)
$$;

CREATE FUNCTION app.rewrap_tenant_key(p_tenant uuid, p_key uuid, p_old_ref text, p_wrapped bytea, p_new_ref text)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE n integer;
BEGIN
  IF p_old_ref = p_new_ref THEN RAISE EXCEPTION 'rewrap to the same master key'; END IF;
  IF octet_length(p_wrapped) NOT BETWEEN 32 AND 4096 THEN RAISE EXCEPTION 'wrapped key size out of range'; END IF;
  UPDATE app.tenant_keys SET wrapped_key = p_wrapped, master_key_ref = p_new_ref
   WHERE tenant_id = p_tenant AND key_id = p_key AND master_key_ref = p_old_ref AND status <> 'DESTROYED';
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n = 1;
END $$;
REVOKE ALL ON FUNCTION app.tenant_keys_for_rewrap(text, integer), app.rewrap_tenant_key(uuid, uuid, text, bytea, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.tenant_keys_for_rewrap(text, integer), app.rewrap_tenant_key(uuid, uuid, text, bytea, text) TO invoiceos_worker;

-- Remaining master-key references (operators check this is empty before removing a retired key from configuration).
CREATE FUNCTION app.master_key_refs()
RETURNS TABLE (master_key_ref text, keys bigint) LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$ SELECT master_key_ref, count(*) FROM app.tenant_keys WHERE status <> 'DESTROYED' GROUP BY 1 $$;
REVOKE ALL ON FUNCTION app.master_key_refs() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.master_key_refs() TO invoiceos_worker;
