-- Threat model G-4: audit actor attribution is bound to the verified session context and to the database role.
-- Before this migration any role with INSERT on app.audit_log could write an arbitrary actor_user_id/actor_kind.
-- Now, for the runtime roles:
--   * actor_user_id and actor_kind must equal the transaction's access context (app.user_id(), app.actor_kind()),
--     which the application sets from the verified cookie session (API) or the claimed job (worker);
--   * invoiceos_app may write only 'user' (with a user) or 'webhook' (without a user) entries;
--   * invoiceos_worker may write only 'worker' entries (user = the job's requester or none);
--   * a named actor must hold (or have held) a membership in the entry's tenant.
-- SECURITY DEFINER entry points owned by the migration owner (create_office, accept_invitation) keep writing their
-- fixed, parameter-derived attribution. Residual risk (documented in the threat model): a role that can run arbitrary
-- SQL can still set its own context to another member of the same tenant; the hash chain has no external anchor yet.

CREATE FUNCTION app.audit_actor_is_member(p_tenant uuid, p_user uuid)
RETURNS boolean LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$ SELECT EXISTS (SELECT 1 FROM app.memberships m WHERE m.tenant_id = p_tenant AND m.user_id = p_user) $$;
REVOKE ALL ON FUNCTION app.audit_actor_is_member(uuid, uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.audit_actor_is_member(uuid, uuid) TO invoiceos_app, invoiceos_worker;

-- SECURITY INVOKER on purpose: current_user is the inserting role (or the owner inside a SECURITY DEFINER entry point).
CREATE FUNCTION app.audit_actor_check() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, app
AS $$
BEGIN
  IF current_user NOT IN ('invoiceos_app', 'invoiceos_worker') THEN RETURN NEW; END IF;
  IF NEW.actor_user_id IS DISTINCT FROM app.user_id() OR NEW.actor_kind IS DISTINCT FROM app.actor_kind() THEN
    RAISE EXCEPTION 'AUDIT_ACTOR_MISMATCH' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF current_user = 'invoiceos_app' AND NOT (
       (NEW.actor_kind = 'user' AND NEW.actor_user_id IS NOT NULL) OR
       (NEW.actor_kind = 'webhook' AND NEW.actor_user_id IS NULL)) THEN
    RAISE EXCEPTION 'AUDIT_ACTOR_KIND_NOT_ALLOWED' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF current_user = 'invoiceos_worker' AND NEW.actor_kind <> 'worker' THEN
    RAISE EXCEPTION 'AUDIT_ACTOR_KIND_NOT_ALLOWED' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF NEW.actor_user_id IS NOT NULL AND NOT app.audit_actor_is_member(NEW.tenant_id, NEW.actor_user_id) THEN
    RAISE EXCEPTION 'AUDIT_ACTOR_NOT_MEMBER' USING ERRCODE = 'insufficient_privilege';
  END IF;
  RETURN NEW;
END $$;
REVOKE ALL ON FUNCTION app.audit_actor_check() FROM PUBLIC;

-- BEFORE triggers fire in name order: audit_actor_bi runs before audit_chain_bi assigns seq and hashes.
CREATE TRIGGER audit_actor_bi BEFORE INSERT ON app.audit_log FOR EACH ROW EXECUTE FUNCTION app.audit_actor_check();
