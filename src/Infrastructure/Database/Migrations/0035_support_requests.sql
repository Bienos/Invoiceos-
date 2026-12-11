-- 0035: support requests (DROP-ONE §7 "support" and "support cost via minimal aggregate telemetry").
--
-- A member files a request (category, subject, message) for their office; members see their own requests, office-scope members
-- (owner, security admin) see all of the office's. Operators work them through InvoiceOS.Migrator support-* commands, which connect as
-- invoiceos_owner and call the functions below: listing shows metadata only; opening a request to read its message and answering it
-- are recorded in the office's own audit chain (actor_kind 'operator', operator name in details), so the customer can see who read it.
-- Each new request increments the aggregate support_request counter. Rows are erased with the office (tenant erasure, 0030).

CREATE TABLE app.support_requests (
  tenant_id       uuid NOT NULL REFERENCES app.offices(id),
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  company_id      uuid,
  category        text NOT NULL CHECK (category IN ('ACCOUNT','KSEF','IMPORT','RECONCILIATION','BILLING','SECURITY','OTHER')),
  subject         text NOT NULL CHECK (length(subject) BETWEEN 3 AND 200),
  message         text NOT NULL CHECK (length(message) BETWEEN 1 AND 4000),
  created_by      uuid NOT NULL REFERENCES app.users(id),
  created_at      timestamptz NOT NULL DEFAULT now(),
  status          text NOT NULL DEFAULT 'OPEN' CHECK (status IN ('OPEN','ANSWERED','CLOSED')),
  answer          text CHECK (length(answer) BETWEEN 1 AND 4000),
  answered_by     text CHECK (length(answered_by) BETWEEN 3 AND 100),
  answered_at     timestamptz,
  first_read_by_operator_at timestamptz,
  PRIMARY KEY (tenant_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  CONSTRAINT support_answer_complete CHECK ((answer IS NULL) = (answered_by IS NULL) AND (answer IS NULL) = (answered_at IS NULL)),
  CONSTRAINT support_answered_has_answer CHECK (status = 'OPEN' OR answer IS NOT NULL)
);
CREATE INDEX support_requests_open_ix ON app.support_requests (created_at) WHERE status = 'OPEN';
CREATE INDEX support_requests_tenant_ix ON app.support_requests (tenant_id, created_at DESC);

ALTER TABLE app.support_requests ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.support_requests FORCE ROW LEVEL SECURITY;
CREATE POLICY support_read ON app.support_requests FOR SELECT
  USING (tenant_id = app.tenant_id() AND (app.office_scope() OR created_by = app.user_id()));
CREATE POLICY support_insert ON app.support_requests FOR INSERT
  WITH CHECK (tenant_id = app.tenant_id() AND created_by = app.user_id() AND status = 'OPEN' AND answer IS NULL AND first_read_by_operator_at IS NULL);
-- Operators (owner functions below) and tenant erasure.
CREATE POLICY support_owner ON app.support_requests TO invoiceos_owner USING (true) WITH CHECK (true);
GRANT SELECT, INSERT ON app.support_requests TO invoiceos_app;

CREATE FUNCTION app.support_request_telemetry() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app AS $$
BEGIN
  PERFORM app.count_telemetry('support_request');
  RETURN NULL;
END $$;
REVOKE ALL ON FUNCTION app.support_request_telemetry() FROM PUBLIC;
CREATE TRIGGER support_requests_telemetry AFTER INSERT ON app.support_requests FOR EACH ROW EXECUTE FUNCTION app.support_request_telemetry();

-- Audit entry written by an operator function into the office's chain (owner may insert; the chain trigger sets the hashes).
CREATE FUNCTION app.support_operator_audit(p_tenant uuid, p_company uuid, p_id uuid, p_action text, p_operator text) RETURNS void
LANGUAGE sql SET search_path = pg_catalog, app AS $$
  INSERT INTO app.audit_log (tenant_id, actor_user_id, actor_kind, company_id, action, object_type, object_id, details, prev_hash, hash)
  VALUES (p_tenant, NULL, 'operator', p_company, p_action, 'support_request', p_id::text, jsonb_build_object('operator', p_operator), '\x'::bytea, '\x'::bytea);
$$;
REVOKE ALL ON FUNCTION app.support_operator_audit(uuid, uuid, uuid, text, text) FROM PUBLIC;

CREATE FUNCTION app.support_check_operator(p_operator text) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  IF p_operator IS NULL OR length(btrim(p_operator)) NOT BETWEEN 3 AND 100 THEN
    RAISE EXCEPTION 'SUPPORT_OPERATOR_NAME_REQUIRED' USING ERRCODE = 'check_violation';
  END IF;
END $$;
REVOKE ALL ON FUNCTION app.support_check_operator(text) FROM PUBLIC;

-- Metadata only (no message, no answer).
CREATE FUNCTION app.support_list(p_status text) RETURNS TABLE (id uuid, tenant_id uuid, office_name text, category text, subject text,
  status text, created_at timestamptz, answered_at timestamptz, read_by_operator boolean)
LANGUAGE sql STABLE SET search_path = pg_catalog, app AS $$
  SELECT r.id, r.tenant_id, o.name, r.category, r.subject, r.status, r.created_at, r.answered_at, r.first_read_by_operator_at IS NOT NULL
  FROM app.support_requests r JOIN app.offices o ON o.id = r.tenant_id
  WHERE p_status IS NULL OR r.status = p_status
  ORDER BY r.created_at
  LIMIT 500;
$$;
REVOKE ALL ON FUNCTION app.support_list(text) FROM PUBLIC;

CREATE FUNCTION app.support_open(p_id uuid, p_operator text) RETURNS TABLE (id uuid, tenant_id uuid, category text, subject text, message text,
  status text, created_at timestamptz, answer text)
LANGUAGE plpgsql SET search_path = pg_catalog, app AS $$
DECLARE r app.support_requests;
BEGIN
  PERFORM app.support_check_operator(p_operator);
  SELECT * INTO r FROM app.support_requests s WHERE s.id = p_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'SUPPORT_REQUEST_NOT_FOUND' USING ERRCODE = 'no_data_found'; END IF;
  UPDATE app.support_requests s SET first_read_by_operator_at = coalesce(s.first_read_by_operator_at, now())
  WHERE s.tenant_id = r.tenant_id AND s.id = r.id;
  PERFORM app.support_operator_audit(r.tenant_id, r.company_id, r.id, 'support.read_by_operator', btrim(p_operator));
  RETURN QUERY SELECT r.id, r.tenant_id, r.category, r.subject, r.message, r.status, r.created_at, r.answer;
END $$;
REVOKE ALL ON FUNCTION app.support_open(uuid, text) FROM PUBLIC;

-- Answers (once) and optionally closes. A closed request cannot be answered again.
CREATE FUNCTION app.support_answer(p_id uuid, p_operator text, p_answer text, p_close boolean) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, app AS $$
DECLARE r app.support_requests;
BEGIN
  PERFORM app.support_check_operator(p_operator);
  IF p_answer IS NULL OR length(btrim(p_answer)) NOT BETWEEN 1 AND 4000 THEN
    RAISE EXCEPTION 'SUPPORT_ANSWER_REQUIRED' USING ERRCODE = 'check_violation';
  END IF;
  SELECT * INTO r FROM app.support_requests s WHERE s.id = p_id FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'SUPPORT_REQUEST_NOT_FOUND' USING ERRCODE = 'no_data_found'; END IF;
  IF r.status = 'CLOSED' THEN RAISE EXCEPTION 'SUPPORT_REQUEST_CLOSED' USING ERRCODE = 'check_violation'; END IF;
  UPDATE app.support_requests s SET answer = btrim(p_answer), answered_by = btrim(p_operator), answered_at = now(),
    status = CASE WHEN p_close THEN 'CLOSED' ELSE 'ANSWERED' END
  WHERE s.tenant_id = r.tenant_id AND s.id = r.id;
  PERFORM app.support_operator_audit(r.tenant_id, r.company_id, r.id, CASE WHEN p_close THEN 'support.answered_and_closed' ELSE 'support.answered' END, btrim(p_operator));
END $$;
REVOKE ALL ON FUNCTION app.support_answer(uuid, text, text, boolean) FROM PUBLIC;
