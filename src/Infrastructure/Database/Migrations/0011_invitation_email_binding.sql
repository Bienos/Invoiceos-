-- Invitations are bound to the invited e-mail address: a leaked link cannot be redeemed by another account.
-- The accepting account's e-mail comes from the identity provider (verified addresses only, enforced at sign-in).
CREATE OR REPLACE FUNCTION app.accept_invitation(p_token_sha256 bytea, p_user uuid)
RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE inv app.invitations; g jsonb; existing text; user_email text;
BEGIN
  SELECT * INTO inv FROM app.invitations WHERE token_sha256 = p_token_sha256 FOR UPDATE;
  IF inv.id IS NULL OR inv.accepted_at IS NOT NULL OR inv.revoked_at IS NOT NULL OR inv.expires_at < now() THEN
    RAISE EXCEPTION 'INVITATION_INVALID' USING ERRCODE = 'invalid_authorization_specification';
  END IF;
  SELECT email INTO user_email FROM app.users WHERE id = p_user AND disabled_at IS NULL;
  IF user_email IS NULL OR lower(btrim(user_email)) <> lower(btrim(inv.email)) THEN
    RAISE EXCEPTION 'INVITATION_EMAIL_MISMATCH' USING ERRCODE = 'invalid_authorization_specification';
  END IF;
  SELECT status INTO existing FROM app.memberships WHERE tenant_id = inv.tenant_id AND user_id = p_user;
  IF existing = 'ACTIVE' THEN RAISE EXCEPTION 'INVITATION_ALREADY_MEMBER' USING ERRCODE = 'unique_violation'; END IF;
  IF existing = 'REVOKED' THEN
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
REVOKE ALL ON FUNCTION app.accept_invitation(bytea, uuid) FROM PUBLIC;
