-- Run as the bootstrap superuser (sees all rows). Exact row counts for every table in app/gw/sim/invoiceos_meta plus content fingerprints.
\set ON_ERROR_STOP on
\pset footer off
CREATE TEMP TABLE drill_counts (tbl text, n bigint);
DO $$
DECLARE r record; n bigint;
BEGIN
  FOR r IN SELECT schemaname, tablename FROM pg_tables WHERE schemaname IN ('app','gw','sim','invoiceos_meta') ORDER BY 1, 2 LOOP
    EXECUTE format('SELECT count(*) FROM %I.%I', r.schemaname, r.tablename) INTO n;
    INSERT INTO drill_counts VALUES (r.schemaname || '.' || r.tablename, n);
  END LOOP;
END $$;
SELECT tbl, n FROM drill_counts WHERE n > 0 ORDER BY tbl;
SELECT count(*) AS tables_total, sum(n) AS rows_total, md5(string_agg(tbl || '=' || n, ',' ORDER BY tbl)) AS counts_fingerprint FROM drill_counts;
SELECT md5(string_agg(id::text || ':' || ksef_number || ':' || gross_total::text || ':' || encode(original_sha256, 'hex'), ',' ORDER BY id)) AS documents_fingerprint FROM app.documents;
SELECT h.tenant_id, (SELECT count(*) FROM app.audit_log a WHERE a.tenant_id = h.tenant_id) AS audit_rows, h.last_seq, encode(h.last_hash, 'hex') AS head_hash
  FROM app.audit_heads h ORDER BY h.tenant_id;
SELECT version, sha256 FROM invoiceos_meta.schema_migrations ORDER BY version;
SELECT rolname, rolsuper, rolbypassrls FROM pg_roles WHERE rolname LIKE 'invoiceos_%' ORDER BY rolname;
SELECT count(*) FILTER (WHERE c.relrowsecurity) AS rls_enabled, count(*) FILTER (WHERE c.relforcerowsecurity) AS rls_forced, count(*) AS app_tables
  FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'app' AND c.relkind = 'r';
SELECT count(*) AS policies FROM pg_policies WHERE schemaname IN ('app','gw','sim');
