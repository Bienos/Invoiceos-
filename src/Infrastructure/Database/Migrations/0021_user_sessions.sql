-- Server-side session registry (threat model F-10). The authentication cookie (Data Protection encrypted) carries a session id;
-- every request checks it here, so logout, "log out everywhere", expiry and user disablement take effect on the next request
-- even for a copied cookie. Control-plane table: no tenant payload, reachable only through the SECURITY DEFINER functions below.
CREATE TABLE app.user_sessions (
  id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  user_id         uuid NOT NULL REFERENCES app.users(id),
  created_at      timestamptz NOT NULL DEFAULT now(),
  expires_at      timestamptz NOT NULL,
  revoked_at      timestamptz,
  revoked_reason  text CHECK (revoked_reason IN ('LOGOUT','LOGOUT_ALL','ADMIN')),
  CONSTRAINT user_sessions_expiry CHECK (expires_at > created_at AND expires_at <= created_at + interval '24 hours'),
  CONSTRAINT user_sessions_revocation CHECK ((revoked_at IS NULL) = (revoked_reason IS NULL))
);
CREATE INDEX user_sessions_user_active_ix ON app.user_sessions (user_id) WHERE revoked_at IS NULL;

ALTER TABLE app.user_sessions ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.user_sessions FORCE ROW LEVEL SECURITY;
CREATE POLICY user_sessions_owner ON app.user_sessions TO invoiceos_owner USING (true) WITH CHECK (true);
REVOKE ALL ON app.user_sessions FROM PUBLIC;

CREATE FUNCTION app.session_open(p_user uuid, p_hours integer)
RETURNS uuid LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  INSERT INTO app.user_sessions (user_id, expires_at)
  SELECT u.id, now() + make_interval(hours => least(greatest(p_hours, 1), 24)) FROM app.users u WHERE u.id = p_user AND u.disabled_at IS NULL
  RETURNING id
$$;

-- True only for an unrevoked, unexpired session of this user whose account is not disabled.
CREATE FUNCTION app.session_active(p_session uuid, p_user uuid)
RETURNS boolean LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT EXISTS (
    SELECT 1 FROM app.user_sessions s JOIN app.users u ON u.id = s.user_id
    WHERE s.id = p_session AND s.user_id = p_user AND s.revoked_at IS NULL AND s.expires_at > now() AND u.disabled_at IS NULL)
$$;

CREATE FUNCTION app.session_revoke(p_session uuid, p_user uuid)
RETURNS integer LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  WITH r AS (UPDATE app.user_sessions SET revoked_at = now(), revoked_reason = 'LOGOUT'
             WHERE id = p_session AND user_id = p_user AND revoked_at IS NULL RETURNING 1)
  SELECT count(*)::integer FROM r
$$;

CREATE FUNCTION app.session_revoke_all(p_user uuid, p_reason text)
RETURNS integer LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  WITH r AS (UPDATE app.user_sessions SET revoked_at = now(), revoked_reason = p_reason
             WHERE user_id = p_user AND revoked_at IS NULL RETURNING 1)
  SELECT count(*)::integer FROM r
$$;

REVOKE ALL ON FUNCTION app.session_open(uuid, integer), app.session_active(uuid, uuid), app.session_revoke(uuid, uuid),
  app.session_revoke_all(uuid, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.session_open(uuid, integer), app.session_active(uuid, uuid), app.session_revoke(uuid, uuid),
  app.session_revoke_all(uuid, text) TO invoiceos_app;
