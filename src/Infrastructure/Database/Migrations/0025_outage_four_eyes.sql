-- Runbook gap OPS-5: KSeF outage declarations were raw INSERTs by an operator as invoiceos_owner, effective immediately and unchecked.
-- Declarations now go through operator functions (invoked by `InvoiceOS.Migrator outage-*`, which connects as invoiceos_owner):
--   propose (PENDING) -> approve by a DIFFERENT operator (ACTIVE) | reject (REJECTED); close sets end_date on an ACTIVE declaration.
-- Runtime roles read ACTIVE declarations only (RLS), so a single operator can never switch offline issuance on.
-- Operator names are recorded as given; the authenticated identity is the cloud principal that ran the one-off task (CloudTrail).

ALTER TABLE app.outage_declarations
  ADD COLUMN status      text NOT NULL DEFAULT 'ACTIVE' CHECK (status IN ('PENDING', 'ACTIVE', 'REJECTED')),
  ADD COLUMN approved_by text,
  ADD COLUMN approved_at timestamptz,
  ADD COLUMN closed_by   text,
  ADD COLUMN closed_at   timestamptz,
  ADD CONSTRAINT outage_four_eyes CHECK (approved_by IS NULL OR approved_by <> entered_by),
  ADD CONSTRAINT outage_operator_names CHECK (length(entered_by) BETWEEN 3 AND 100 AND (approved_by IS NULL OR length(approved_by) BETWEEN 3 AND 100));
-- Rows that existed before (entered under the old runbook) stay ACTIVE; everything new starts PENDING.
ALTER TABLE app.outage_declarations ALTER COLUMN status SET DEFAULT 'PENDING';

DROP POLICY outages_read ON app.outage_declarations;
CREATE POLICY outages_read ON app.outage_declarations FOR SELECT USING (status = 'ACTIVE');

CREATE FUNCTION app.outage_propose(p_mode text, p_start date, p_end date, p_total_failure boolean, p_reference text,
                                   p_environment text, p_operator text)
RETURNS uuid LANGUAGE plpgsql SET search_path = pg_catalog, app
AS $$
DECLARE v_id uuid;
BEGIN
  -- The basis must be an official public announcement on a gov.pl host (MF/KSeF pages), never our own errors or timeouts.
  IF p_reference !~ '^https://([a-z0-9-]+\.)*gov\.pl/' THEN
    RAISE EXCEPTION 'OUTAGE_REFERENCE_NOT_OFFICIAL: reference must be an https URL on a gov.pl host' USING ERRCODE = 'check_violation';
  END IF;
  IF p_start > current_date + 1 THEN RAISE EXCEPTION 'OUTAGE_START_IN_FUTURE' USING ERRCODE = 'check_violation'; END IF;
  INSERT INTO app.outage_declarations (mode, start_date, end_date, total_failure, official_reference, environment, entered_by, status)
  VALUES (p_mode, p_start, p_end, p_total_failure, p_reference, p_environment, p_operator, 'PENDING')
  RETURNING id INTO v_id;
  RETURN v_id;
END $$;

CREATE FUNCTION app.outage_decide(p_id uuid, p_operator text, p_approve boolean)
RETURNS text LANGUAGE plpgsql SET search_path = pg_catalog, app
AS $$
DECLARE d app.outage_declarations;
BEGIN
  SELECT * INTO d FROM app.outage_declarations WHERE id = p_id FOR UPDATE;
  IF d.id IS NULL THEN RAISE EXCEPTION 'OUTAGE_NOT_FOUND' USING ERRCODE = 'no_data_found'; END IF;
  IF d.status <> 'PENDING' THEN RAISE EXCEPTION 'OUTAGE_NOT_PENDING: %', d.status USING ERRCODE = 'check_violation'; END IF;
  IF lower(trim(p_operator)) = lower(trim(d.entered_by)) THEN
    RAISE EXCEPTION 'OUTAGE_FOUR_EYES: the proposing operator cannot decide' USING ERRCODE = 'insufficient_privilege';
  END IF;
  UPDATE app.outage_declarations
     SET status = CASE WHEN p_approve THEN 'ACTIVE' ELSE 'REJECTED' END, approved_by = p_operator, approved_at = now()
   WHERE id = p_id;
  RETURN CASE WHEN p_approve THEN 'ACTIVE' ELSE 'REJECTED' END;
END $$;

CREATE FUNCTION app.outage_close(p_id uuid, p_end date, p_operator text)
RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog, app
AS $$
DECLARE d app.outage_declarations;
BEGIN
  SELECT * INTO d FROM app.outage_declarations WHERE id = p_id FOR UPDATE;
  IF d.id IS NULL THEN RAISE EXCEPTION 'OUTAGE_NOT_FOUND' USING ERRCODE = 'no_data_found'; END IF;
  IF d.status <> 'ACTIVE' THEN RAISE EXCEPTION 'OUTAGE_NOT_ACTIVE: %', d.status USING ERRCODE = 'check_violation'; END IF;
  IF d.end_date IS NOT NULL THEN RAISE EXCEPTION 'OUTAGE_ALREADY_CLOSED' USING ERRCODE = 'check_violation'; END IF;
  IF p_end < d.start_date THEN RAISE EXCEPTION 'OUTAGE_END_BEFORE_START' USING ERRCODE = 'check_violation'; END IF;
  UPDATE app.outage_declarations SET end_date = p_end, closed_by = p_operator, closed_at = now() WHERE id = p_id;
END $$;

-- Operator functions run only as the owner: no runtime role may call them.
REVOKE ALL ON FUNCTION app.outage_propose(text, date, date, boolean, text, text, text), app.outage_decide(uuid, text, boolean),
  app.outage_close(uuid, date, text) FROM PUBLIC;
