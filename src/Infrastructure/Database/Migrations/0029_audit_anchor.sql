-- External anchoring of the per-tenant audit hash chain (threat model G-4 residual) and RLS-independent verification (F-8).
--
-- The worker periodically verifies each tenant's chain segment written since the last anchor and copies the head (seq, hash) to an
-- external append-only sink (S3 Object Lock in the AWS reference deployment). app.audit_anchors only records what was anchored so
-- the next run can verify incrementally; it is NOT the evidence. Verification (worker --verify-audit-anchors) reads the anchors back
-- from the sink and compares each one with the chain in the database, so a rewrite of history that recomputes every hash and the
-- head is still detected at the first anchored seq it changes.

CREATE TABLE app.audit_anchors (
  tenant_id   uuid NOT NULL REFERENCES app.offices(id),
  seq         bigint NOT NULL CHECK (seq > 0),
  hash        bytea NOT NULL CHECK (length(hash) = 32),
  sink        text NOT NULL CHECK (sink IN ('S3_OBJECT_LOCK','FILE')),
  sink_ref    text NOT NULL CHECK (length(sink_ref) BETWEEN 1 AND 1024),
  anchored_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, seq)
);
ALTER TABLE app.audit_anchors ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.audit_anchors FORCE ROW LEVEL SECURITY;
CREATE POLICY audit_anchors_owner ON app.audit_anchors TO invoiceos_owner USING (true) WITH CHECK (true);
CREATE TRIGGER audit_anchors_no_update BEFORE UPDATE OR DELETE ON app.audit_anchors FOR EACH ROW EXECUTE FUNCTION app.reject_mutation();
CREATE TRIGGER audit_anchors_no_truncate BEFORE TRUNCATE ON app.audit_anchors FOR EACH STATEMENT EXECUTE FUNCTION app.reject_mutation();
REVOKE ALL ON app.audit_anchors FROM PUBLIC;

-- Verifies the chain of one tenant after (p_from_seq, p_from_hash); (0, '\x00') verifies from the start.
-- broken_seq is the first entry that does not verify (NULL when intact); last_seq/last_hash are the last verified entry.
CREATE FUNCTION app.audit_segment_verify(p_tenant uuid, p_from_seq bigint, p_from_hash bytea)
RETURNS TABLE (broken_seq bigint, last_seq bigint, last_hash bytea, entries bigint)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE
  prev bytea := p_from_hash;
  expected bigint := p_from_seq + 1;
  n bigint := 0;
  a app.audit_log;
BEGIN
  IF p_tenant IS NULL OR p_from_seq IS NULL OR p_from_seq < 0 OR p_from_hash IS NULL THEN
    RAISE EXCEPTION 'invalid audit segment' USING ERRCODE = '22023';
  END IF;
  FOR a IN SELECT * FROM app.audit_log l WHERE l.tenant_id = p_tenant AND l.seq > p_from_seq ORDER BY l.seq LOOP
    IF a.seq <> expected OR a.prev_hash <> prev OR a.hash <> sha256(prev || app.audit_canonical(a)) THEN
      RETURN QUERY SELECT a.seq, expected - 1, prev, n;
      RETURN;
    END IF;
    prev := a.hash;
    expected := expected + 1;
    n := n + 1;
  END LOOP;
  RETURN QUERY SELECT NULL::bigint, expected - 1, prev, n;
END $$;
REVOKE ALL ON FUNCTION app.audit_segment_verify(uuid, bigint, bytea) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.audit_segment_verify(uuid, bigint, bytea) TO invoiceos_worker;

-- F-8: verification for the API, independent of the caller's row visibility. Verifies the whole chain of the transaction's tenant
-- (never another tenant) and reports the latest anchor recorded for it. Requires a verified user and tenant context; the API also
-- requires the OfficeAuditRead permission.
CREATE FUNCTION app.audit_verify_current()
RETURNS TABLE (broken_seq bigint, entries bigint, head_seq bigint, last_anchor_seq bigint, last_anchored_at timestamptz)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE
  t uuid := app.tenant_id();
  v record;
BEGIN
  IF t IS NULL OR app.user_id() IS NULL THEN
    RAISE EXCEPTION 'tenant and user context required' USING ERRCODE = '42501';
  END IF;
  SELECT * INTO v FROM app.audit_segment_verify(t, 0, '\x00'::bytea);
  RETURN QUERY
    SELECT v.broken_seq,
           (SELECT count(*) FROM app.audit_log l WHERE l.tenant_id = t),
           (SELECT h.last_seq FROM app.audit_heads h WHERE h.tenant_id = t),
           x.seq, x.anchored_at
    FROM (SELECT NULL) d
    LEFT JOIN LATERAL (SELECT an.seq, an.anchored_at FROM app.audit_anchors an WHERE an.tenant_id = t ORDER BY an.seq DESC LIMIT 1) x ON true;
END $$;
REVOKE ALL ON FUNCTION app.audit_verify_current() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.audit_verify_current() TO invoiceos_app;

-- Tenants whose chain advanced past the last recorded anchor, with the point incremental verification starts from.
CREATE FUNCTION app.audit_anchor_due(p_limit integer)
RETURNS TABLE (tenant_id uuid, from_seq bigint, from_hash bytea, head_seq bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT h.tenant_id, coalesce(x.seq, 0), coalesce(x.hash, '\x00'::bytea), h.last_seq
  FROM app.audit_heads h
  LEFT JOIN LATERAL (SELECT an.seq, an.hash FROM app.audit_anchors an WHERE an.tenant_id = h.tenant_id ORDER BY an.seq DESC LIMIT 1) x ON true
  WHERE h.last_seq > coalesce(x.seq, 0)
  ORDER BY h.tenant_id
  LIMIT least(greatest(p_limit, 1), 1000)
$$;
REVOKE ALL ON FUNCTION app.audit_anchor_due(integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.audit_anchor_due(integer) TO invoiceos_worker;

-- Hash of one chain entry (NULL when the entry does not exist), for comparing an anchor read back from the sink.
CREATE FUNCTION app.audit_hash_at(p_tenant uuid, p_seq bigint) RETURNS bytea
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$ SELECT l.hash FROM app.audit_log l WHERE l.tenant_id = p_tenant AND l.seq = p_seq $$;
REVOKE ALL ON FUNCTION app.audit_hash_at(uuid, bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.audit_hash_at(uuid, bigint) TO invoiceos_worker;

-- Records an anchor after the sink accepted it. Refuses an anchor that does not match the chain entry it names; idempotent for
-- the same (tenant, seq, hash).
CREATE FUNCTION app.record_audit_anchor(p_tenant uuid, p_seq bigint, p_hash bytea, p_sink text, p_sink_ref text) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE
  existing bytea;
BEGIN
  IF app.audit_hash_at(p_tenant, p_seq) IS DISTINCT FROM p_hash THEN
    RAISE EXCEPTION 'anchor does not match the audit chain' USING ERRCODE = '23514';
  END IF;
  SELECT an.hash INTO existing FROM app.audit_anchors an WHERE an.tenant_id = p_tenant AND an.seq = p_seq;
  IF FOUND THEN
    IF existing <> p_hash THEN RAISE EXCEPTION 'conflicting anchor' USING ERRCODE = '23505'; END IF;
    RETURN false;
  END IF;
  INSERT INTO app.audit_anchors (tenant_id, seq, hash, sink, sink_ref) VALUES (p_tenant, p_seq, p_hash, p_sink, p_sink_ref);
  RETURN true;
END $$;
REVOKE ALL ON FUNCTION app.record_audit_anchor(uuid, bigint, bytea, text, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.record_audit_anchor(uuid, bigint, bytea, text, text) TO invoiceos_worker;

-- Anchors recorded in the database, for detecting anchors that are missing from the sink.
CREATE FUNCTION app.audit_anchors_recorded(p_only_tenant uuid)
RETURNS TABLE (tenant_id uuid, seq bigint, hash bytea, sink text, sink_ref text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT an.tenant_id, an.seq, an.hash, an.sink, an.sink_ref FROM app.audit_anchors an
  WHERE p_only_tenant IS NULL OR an.tenant_id = p_only_tenant ORDER BY an.tenant_id, an.seq
$$;
REVOKE ALL ON FUNCTION app.audit_anchors_recorded(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.audit_anchors_recorded(uuid) TO invoiceos_worker;

-- The caller-RLS verifier (F-8) is superseded by app.audit_verify_current() for runtime roles.
REVOKE EXECUTE ON FUNCTION app.audit_verify(uuid) FROM invoiceos_app, invoiceos_worker;
