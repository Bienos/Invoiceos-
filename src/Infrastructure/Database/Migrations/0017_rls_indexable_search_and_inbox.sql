-- 0017 index-usable search and exception-inbox ordering under row-level security. Executed as invoiceos_owner.
--
-- Under RLS, PostgreSQL uses a user predicate as an index condition only when every function in it that touches a column is
-- leakproof. textlike (LIKE), lower(col) and CASE-on-column expressions are not, so with 100 000 documents / 200 000 findings the
-- document search (p50 1.9 s) and the findings queue (p50 2.2 s, p95 4.9 s, 20 users) scanned and sorted whole company partitions.
-- Measured in tools/Bench; see docs/perf. The fixes below keep the same results and make the predicates leakproof:
--   * search uses byte-wise prefix ranges (text_pattern_ge / text_pattern_lt are leakproof) on text_pattern_ops indexes, with the
--     case-folded invoice number stored as a generated column (lower() is evaluated at write time, not in the predicate);
--   * the inbox orders by a stored severity rank instead of a CASE expression.
-- Prefix search also stops treating user-typed % and _ as LIKE wildcards.

-- Smallest string greater than every string that starts with p (byte-wise/UTF-8 code point order), or NULL when none exists.
-- Only ever applied to query parameters, never to columns.
CREATE FUNCTION app.prefix_upper(p text) RETURNS text LANGUAGE plpgsql IMMUTABLE STRICT PARALLEL SAFE AS $$
DECLARE
  s text := p;
  c integer;
BEGIN
  WHILE length(s) > 0 LOOP
    c := ascii(right(s, 1));
    s := left(s, -1);
    IF c < 1114111 THEN
      c := c + 1;
      IF c BETWEEN 55296 AND 57343 THEN c := 57344; END IF; -- skip UTF-16 surrogate code points (not valid in UTF-8)
      RETURN s || chr(c);
    END IF;
  END LOOP;
  RETURN NULL;
END
$$;
REVOKE ALL ON FUNCTION app.prefix_upper(text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.prefix_upper(text) TO invoiceos_app, invoiceos_worker;

ALTER TABLE app.documents ADD COLUMN invoice_number_lc text GENERATED ALWAYS AS (lower(invoice_number)) STORED;
-- text_pattern_ops indexes also serve equality, so the old default-collation indexes on these columns are replaced.
DROP INDEX app.documents_number_ix;
DROP INDEX app.documents_ksefno_ix;
DROP INDEX app.documents_issuer_ix;
CREATE INDEX documents_number_prefix_ix ON app.documents (tenant_id, company_id, invoice_number_lc text_pattern_ops);
CREATE INDEX documents_ksefno_prefix_ix ON app.documents (tenant_id, company_id, ksef_number text_pattern_ops) WHERE ksef_number IS NOT NULL;
CREATE INDEX documents_issuer_prefix_ix ON app.documents (tenant_id, company_id, issuer_nip text_pattern_ops);
CREATE INDEX documents_buyer_prefix_ix ON app.documents (tenant_id, company_id, buyer_nip text_pattern_ops);

ALTER TABLE app.findings ADD COLUMN severity_rank smallint NOT NULL
  GENERATED ALWAYS AS (CASE severity WHEN 'High' THEN 4 WHEN 'Medium' THEN 3 WHEN 'Low' THEN 2 ELSE 1 END) STORED;
-- One company's inbox (the common view) and the cross-company inbox, both in keyset order, active statuses only.
CREATE INDEX findings_queue_company_ix ON app.findings (tenant_id, company_id, severity_rank DESC, updated_at DESC, id DESC)
  WHERE review_status IN ('OPEN','IN_REVIEW','REOPENED');
CREATE INDEX findings_queue_tenant_ix ON app.findings (tenant_id, severity_rank DESC, updated_at DESC, id DESC)
  WHERE review_status IN ('OPEN','IN_REVIEW','REOPENED');
