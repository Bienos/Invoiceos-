-- 0012 gateways: gateway-private state (schema gw) and the DEMO simulator's synthetic KSeF state (schema sim).
-- Executed as invoiceos_owner.
--  * gw.* is reachable only by the gateway roles (read gateway: export operations/pages; write gateway: sessions and the send ledger).
--    Application and worker roles have no access. Payload columns hold AES-GCM ciphertext sealed by the gateway with a key the
--    database never sees.
--  * sim.* is reachable only by invoiceos_sim. It holds synthetic DEMO data for demo companies; never real KSeF data.
--  * Both schemas use forced RLS keyed on per-transaction settings (gw.tenant_id/gw.company_id, sim.tenant_id/sim.company_id) set
--    with set_config(..., is_local => true) after the gateway has verified the connection against app.connections.

-- ---------------------------------------------------------------------------------------------
-- Connection context for gateways (adds is_demo; the original function stays for compatibility).
-- ---------------------------------------------------------------------------------------------
CREATE FUNCTION app.gateway_connection_context(p_tenant uuid, p_company uuid, p_connection uuid, p_purpose text, p_expected_epoch integer)
RETURNS TABLE (ok boolean, reason text, environment text, context_nip text, auth_method text, is_demo boolean)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE st record; demo boolean;
BEGIN
  SELECT * INTO st FROM app.gateway_connection_state(p_tenant, p_company, p_connection, p_purpose, p_expected_epoch);
  SELECT co.is_demo INTO demo FROM app.companies co WHERE co.tenant_id = p_tenant AND co.id = p_company;
  -- Defence in depth: the synthetic simulator is only ever reachable for demo companies, and demo companies never reach KSeF.
  IF st.ok AND (coalesce(demo, false) <> (st.environment = 'DEMO')) THEN
    RETURN QUERY SELECT false, 'DEMO_ENVIRONMENT_MISMATCH', st.environment, NULL::text, NULL::text, coalesce(demo, false); RETURN;
  END IF;
  RETURN QUERY SELECT st.ok, st.reason, st.environment, st.context_nip, st.auth_method, coalesce(demo, false);
END $$;

-- Credential storage bound to the revocation epoch the API authorized (a revoke between upload and store is detected).
CREATE FUNCTION app.gateway_store_credential(p_tenant uuid, p_company uuid, p_connection uuid, p_purpose text, p_expected_epoch integer,
                                             p_key_ref text, p_ciphertext bytea)
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE c app.connections;
BEGIN
  SELECT * INTO c FROM app.connections WHERE tenant_id = p_tenant AND company_id = p_company AND id = p_connection FOR UPDATE;
  IF c.id IS NULL OR c.kind <> p_purpose OR c.environment = 'DEMO' OR c.status NOT IN ('PENDING','ACTIVE','EXPIRED') THEN
    RAISE EXCEPTION 'CONNECTION_NOT_WRITABLE' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF c.revocation_epoch <> p_expected_epoch THEN
    RAISE EXCEPTION 'CONNECTION_EPOCH_CHANGED' USING ERRCODE = 'insufficient_privilege';
  END IF;
  INSERT INTO app.connection_secrets (tenant_id, company_id, connection_id, purpose, key_ref, ciphertext)
  VALUES (p_tenant, p_company, p_connection, p_purpose, p_key_ref, p_ciphertext)
  ON CONFLICT (tenant_id, company_id, connection_id) DO UPDATE SET key_ref = excluded.key_ref, ciphertext = excluded.ciphertext, created_at = now();
END $$;

REVOKE ALL ON FUNCTION app.gateway_connection_context(uuid, uuid, uuid, text, integer) FROM PUBLIC;
REVOKE ALL ON FUNCTION app.gateway_store_credential(uuid, uuid, uuid, text, integer, text, bytea) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION app.gateway_store_credential(uuid, uuid, uuid, text, text, bytea) FROM invoiceos_gw_read, invoiceos_gw_write;
GRANT EXECUTE ON FUNCTION app.gateway_connection_context(uuid, uuid, uuid, text, integer) TO invoiceos_gw_read, invoiceos_gw_write;
GRANT EXECUTE ON FUNCTION app.gateway_store_credential(uuid, uuid, uuid, text, integer, text, bytea) TO invoiceos_gw_read, invoiceos_gw_write;

-- ---------------------------------------------------------------------------------------------
-- gw: gateway-private state
-- ---------------------------------------------------------------------------------------------
CREATE SCHEMA gw AUTHORIZATION invoiceos_owner;
REVOKE ALL ON SCHEMA gw FROM PUBLIC;
GRANT USAGE ON SCHEMA gw TO invoiceos_gw_read, invoiceos_gw_write;

CREATE FUNCTION gw.tenant_id() RETURNS uuid LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT nullif(current_setting('gw.tenant_id', true), '')::uuid $$;
CREATE FUNCTION gw.company_id() RETURNS uuid LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT nullif(current_setting('gw.company_id', true), '')::uuid $$;
GRANT EXECUTE ON FUNCTION gw.tenant_id(), gw.company_id() TO invoiceos_gw_read, invoiceos_gw_write;

-- One KSeF export operation started by the read gateway. The export's AES key/IV are sealed (AES-GCM) with the gateway credential key.
CREATE TABLE gw.export_operations (
  tenant_id         uuid NOT NULL,
  company_id        uuid NOT NULL,
  connection_id     uuid NOT NULL,
  reference_number  text NOT NULL CHECK (length(reference_number) BETWEEN 1 AND 100),
  environment       text NOT NULL CHECK (environment IN ('TEST','PROD')),
  subject_type      text NOT NULL CHECK (subject_type IN ('Subject1','Subject2','Subject3','SubjectAuthorized')),
  key_ref           text NOT NULL,
  sealed_key        bytea NOT NULL,
  status            text NOT NULL DEFAULT 'STARTED' CHECK (status IN ('STARTED','UNPACKING','UNPACKED','FAILED')),
  unpack_started_at timestamptz,
  status_code       integer,
  page_count        integer,
  invoice_count     integer,
  is_truncated      boolean,
  last_psd          timestamptz,
  hwm               timestamptz,
  issue_count       integer NOT NULL DEFAULT 0,
  created_at        timestamptz NOT NULL DEFAULT now(),
  unpacked_at       timestamptz,
  expires_at        timestamptz NOT NULL,
  PRIMARY KEY (tenant_id, company_id, connection_id, reference_number)
);
CREATE INDEX export_operations_expiry_ix ON gw.export_operations (expires_at);

-- Unpacked, re-paginated invoices of an export (sealed JSON pages). Deleted with the operation when it expires.
CREATE TABLE gw.export_pages (
  tenant_id         uuid NOT NULL,
  company_id        uuid NOT NULL,
  connection_id     uuid NOT NULL,
  reference_number  text NOT NULL,
  page_index        integer NOT NULL CHECK (page_index >= 0),
  key_ref           text NOT NULL,
  sealed_payload    bytea NOT NULL,
  PRIMARY KEY (tenant_id, company_id, connection_id, reference_number, page_index),
  FOREIGN KEY (tenant_id, company_id, connection_id, reference_number) REFERENCES gw.export_operations ON DELETE CASCADE
);

-- Online (interactive) sessions opened by the write gateway; the session AES key/IV are sealed like export keys.
CREATE TABLE gw.write_sessions (
  tenant_id         uuid NOT NULL,
  company_id        uuid NOT NULL,
  connection_id     uuid NOT NULL,
  connection_epoch  integer NOT NULL,
  reference_number  text NOT NULL CHECK (length(reference_number) BETWEEN 1 AND 100),
  environment       text NOT NULL CHECK (environment IN ('TEST','PROD')),
  form_system_code  text NOT NULL,
  form_schema_version text NOT NULL,
  key_ref           text NOT NULL,
  sealed_key        bytea NOT NULL,
  opened_at         timestamptz NOT NULL DEFAULT now(),
  valid_until       timestamptz,
  last_used_at      timestamptz NOT NULL DEFAULT now(),
  invoice_count     integer NOT NULL DEFAULT 0,
  closed_at         timestamptz,
  close_error       text,
  PRIMARY KEY (tenant_id, company_id, connection_id, reference_number)
);
CREATE INDEX write_sessions_open_ix ON gw.write_sessions (tenant_id, company_id, connection_id) WHERE closed_at IS NULL;

-- Send ledger: one row per submission attempt, inserted BEFORE the network call. A second request for the same attempt never
-- reaches KSeF again: it receives the recorded outcome, or KSEF_OUTCOME_UNKNOWN while the first send is unresolved.
CREATE TABLE gw.write_sends (
  tenant_id         uuid NOT NULL,
  company_id        uuid NOT NULL,
  attempt_id        uuid NOT NULL,
  invoice_id        uuid NOT NULL,
  connection_id     uuid NOT NULL,
  idempotency_key   text NOT NULL CHECK (length(idempotency_key) BETWEEN 1 AND 300),
  xml_sha256        text NOT NULL CHECK (xml_sha256 ~ '^[0-9a-f]{64}$'),
  status            text NOT NULL DEFAULT 'SENDING' CHECK (status IN ('SENDING','SENT','REJECTED','UNKNOWN','NOT_SENT')),
  session_reference text,
  element_reference text,
  status_code       integer,
  status_description text,
  created_at        timestamptz NOT NULL DEFAULT now(),
  finished_at       timestamptz,
  PRIMARY KEY (tenant_id, company_id, attempt_id)
);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['export_operations','export_pages','write_sessions','write_sends'] LOOP
    EXECUTE format('ALTER TABLE gw.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE gw.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format('CREATE POLICY %I ON gw.%I USING (tenant_id = gw.tenant_id() AND company_id = gw.company_id()) '
                   'WITH CHECK (tenant_id = gw.tenant_id() AND company_id = gw.company_id())', t || '_scope', t);
  END LOOP;
END $$;

GRANT SELECT, INSERT, UPDATE, DELETE ON gw.export_operations, gw.export_pages TO invoiceos_gw_read;
GRANT SELECT, INSERT, UPDATE ON gw.write_sessions, gw.write_sends TO invoiceos_gw_write;

-- Housekeeping without tenant context: expired export payloads are deleted (counts only are returned).
CREATE FUNCTION gw.purge_expired_exports() RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gw
AS $$
DECLARE n integer;
BEGIN
  DELETE FROM gw.export_operations WHERE expires_at < now();
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;

-- Sessions due for closing (idle or near expiry). Returns identifiers only; closing re-validates the connection like any other call.
CREATE FUNCTION gw.sessions_due_for_close(p_idle_seconds integer, p_limit integer)
RETURNS TABLE (tenant_id uuid, company_id uuid, connection_id uuid, connection_epoch integer, reference_number text, environment text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, gw
AS $$
  SELECT s.tenant_id, s.company_id, s.connection_id, s.connection_epoch, s.reference_number, s.environment FROM gw.write_sessions s
  WHERE s.closed_at IS NULL AND (s.last_used_at < now() - make_interval(secs => p_idle_seconds) OR s.valid_until < now() + interval '5 minutes')
  ORDER BY s.last_used_at LIMIT p_limit
$$;

REVOKE ALL ON FUNCTION gw.purge_expired_exports(), gw.sessions_due_for_close(integer, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION gw.purge_expired_exports() TO invoiceos_gw_read;
GRANT EXECUTE ON FUNCTION gw.sessions_due_for_close(integer, integer) TO invoiceos_gw_write;

-- ---------------------------------------------------------------------------------------------
-- sim: synthetic KSeF simulator state for DEMO companies only (role invoiceos_sim)
-- ---------------------------------------------------------------------------------------------
CREATE SCHEMA sim AUTHORIZATION invoiceos_owner;
REVOKE ALL ON SCHEMA sim FROM PUBLIC;
GRANT USAGE ON SCHEMA sim TO invoiceos_sim;

CREATE FUNCTION sim.tenant_id() RETURNS uuid LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT nullif(current_setting('sim.tenant_id', true), '')::uuid $$;
CREATE FUNCTION sim.company_id() RETURNS uuid LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT nullif(current_setting('sim.company_id', true), '')::uuid $$;
GRANT EXECUTE ON FUNCTION sim.tenant_id(), sim.company_id() TO invoiceos_sim;

CREATE TABLE sim.invoices (
  tenant_id          uuid NOT NULL,
  company_id         uuid NOT NULL,
  id                 uuid NOT NULL,
  direction          text NOT NULL CHECK (direction IN ('OUTGOING','INCOMING')),
  seller_nip         text NOT NULL,
  buyer_nip          text,
  invoice_number     text NOT NULL,
  issue_date         date,
  ksef_number        text CHECK (ksef_number LIKE 'DEMO-%'),
  xml                bytea NOT NULL,
  sha256_hex         text NOT NULL CHECK (sha256_hex ~ '^[0-9a-f]{64}$'),
  hash_b64           text NOT NULL,
  session_reference  text,
  element_reference  text,
  offline            boolean NOT NULL DEFAULT false,
  status_code        integer NOT NULL,
  status_description text NOT NULL,
  received_at        timestamptz NOT NULL DEFAULT now(),
  ready_at           timestamptz NOT NULL DEFAULT now(),
  permanent_storage_date timestamptz,
  PRIMARY KEY (tenant_id, company_id, id)
);
CREATE UNIQUE INDEX sim_invoices_ksef_uq ON sim.invoices (tenant_id, company_id, ksef_number) WHERE ksef_number IS NOT NULL;
CREATE UNIQUE INDEX sim_invoices_element_uq ON sim.invoices (tenant_id, company_id, element_reference) WHERE element_reference IS NOT NULL;
CREATE INDEX sim_invoices_psd_ix ON sim.invoices (tenant_id, company_id, direction, permanent_storage_date);

CREATE TABLE sim.sessions (
  tenant_id          uuid NOT NULL,
  company_id         uuid NOT NULL,
  connection_id      uuid NOT NULL,
  reference_number   text NOT NULL,
  opened_at          timestamptz NOT NULL DEFAULT now(),
  closed_at          timestamptz,
  PRIMARY KEY (tenant_id, company_id, reference_number)
);

CREATE TABLE sim.exports (
  tenant_id          uuid NOT NULL,
  company_id         uuid NOT NULL,
  reference_number   text NOT NULL,
  subject_type       text NOT NULL,
  window_from        timestamptz NOT NULL,
  window_to          timestamptz,
  hwm                timestamptz NOT NULL,
  created_at         timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, reference_number)
);

CREATE TABLE sim.seeds (
  tenant_id          uuid NOT NULL,
  company_id         uuid NOT NULL,
  seeded_at          timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id)
);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['invoices','sessions','exports','seeds'] LOOP
    EXECUTE format('ALTER TABLE sim.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE sim.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format('CREATE POLICY %I ON sim.%I USING (tenant_id = sim.tenant_id() AND company_id = sim.company_id()) '
                   'WITH CHECK (tenant_id = sim.tenant_id() AND company_id = sim.company_id())', t || '_scope', t);
  END LOOP;
END $$;

GRANT SELECT, INSERT, UPDATE ON sim.invoices, sim.sessions, sim.exports, sim.seeds TO invoiceos_sim;
