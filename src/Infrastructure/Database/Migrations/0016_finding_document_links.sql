-- 0016 finding -> document link index. Executed as invoiceos_owner, in one transaction.
--
-- Why: "open findings for this document" was answered with findings.ksef_record_ids @> ARRAY[id]. Under row-level security the
-- array-containment operator is not leakproof, so PostgreSQL may not use the GIN index below the RLS predicate: every document
-- row scanned all findings of the company (measured: 210 ms for one 50-row page at 4 000 findings, linear in findings).
-- This table holds the same relation keyed by uuid (equality on uuid is leakproof, so the btree index stays usable under RLS).
-- It is derived data: maintained only by the trigger below from findings.ksef_record_ids / erp_record_ids, never written by
-- application code. Record ids that are not uuids (none are written today) are not linked; the arrays remain the source of truth.

CREATE TABLE app.finding_document_links (
  tenant_id   uuid NOT NULL,
  company_id  uuid NOT NULL,
  document_id uuid NOT NULL,
  finding_id  uuid NOT NULL,
  PRIMARY KEY (tenant_id, company_id, document_id, finding_id),
  FOREIGN KEY (tenant_id, company_id, finding_id) REFERENCES app.findings (tenant_id, company_id, id) ON DELETE CASCADE
);
CREATE INDEX finding_document_links_finding_ix ON app.finding_document_links (tenant_id, company_id, finding_id);

ALTER TABLE app.finding_document_links ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.finding_document_links FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_company ON app.finding_document_links
  USING (tenant_id = app.tenant_id() AND company_id = ANY (app.company_ids()))
  WITH CHECK (tenant_id = app.tenant_id() AND company_id = ANY (app.company_ids()));
REVOKE ALL ON app.finding_document_links FROM PUBLIC;
-- DELETE is needed only by the trigger (runs as the invoking role) when a finding's record ids change.
GRANT SELECT, INSERT, DELETE ON app.finding_document_links TO invoiceos_app, invoiceos_worker;

CREATE FUNCTION app.finding_links_sync() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'UPDATE' THEN
    IF NEW.ksef_record_ids IS NOT DISTINCT FROM OLD.ksef_record_ids AND NEW.erp_record_ids IS NOT DISTINCT FROM OLD.erp_record_ids THEN
      RETURN NULL;
    END IF;
    DELETE FROM app.finding_document_links WHERE tenant_id = NEW.tenant_id AND company_id = NEW.company_id AND finding_id = NEW.id;
  END IF;
  INSERT INTO app.finding_document_links (tenant_id, company_id, document_id, finding_id)
  SELECT DISTINCT NEW.tenant_id, NEW.company_id, r::uuid, NEW.id
  FROM unnest(NEW.ksef_record_ids || NEW.erp_record_ids) AS r
  WHERE r ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
  ON CONFLICT DO NOTHING;
  RETURN NULL;
END
$$;
REVOKE ALL ON FUNCTION app.finding_links_sync() FROM PUBLIC;

CREATE TRIGGER findings_links_sync AFTER INSERT OR UPDATE OF ksef_record_ids, erp_record_ids ON app.findings
  FOR EACH ROW EXECUTE FUNCTION app.finding_links_sync();

-- Backfill and corrections over all tenants. The owner is subject to FORCE RLS, so FORCE is lifted only inside this
-- transaction (the owner then bypasses RLS as table owner) and restored before commit; a failure rolls everything back.
ALTER TABLE app.findings NO FORCE ROW LEVEL SECURITY;
ALTER TABLE app.finding_document_links NO FORCE ROW LEVEL SECURITY;
ALTER TABLE app.erp_exports NO FORCE ROW LEVEL SECURITY;
ALTER TABLE app.posting_proposals NO FORCE ROW LEVEL SECURITY;

INSERT INTO app.finding_document_links (tenant_id, company_id, document_id, finding_id)
SELECT DISTINCT f.tenant_id, f.company_id, r::uuid, f.id
FROM app.findings f, unnest(f.ksef_record_ids || f.erp_record_ids) AS r
WHERE r ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
ON CONFLICT DO NOTHING;

-- 0014's correction ran under FORCE RLS without tenant context and therefore matched no rows; apply it for real.
UPDATE app.erp_exports e SET status = 'PARTIALLY_CONFIRMED'
WHERE e.status = 'CONFIRMATION_IMPORTED'
  AND EXISTS (SELECT 1 FROM app.posting_proposals p
              WHERE p.tenant_id = e.tenant_id AND p.company_id = e.company_id AND p.export_id = e.id AND p.status = 'EXPORTED');

ALTER TABLE app.findings FORCE ROW LEVEL SECURITY;
ALTER TABLE app.finding_document_links FORCE ROW LEVEL SECURITY;
ALTER TABLE app.erp_exports FORCE ROW LEVEL SECURITY;
ALTER TABLE app.posting_proposals FORCE ROW LEVEL SECURITY;

-- The GIN indexes cannot be used under RLS (see above) and only cost write time.
DROP INDEX app.findings_ksef_ids_gin;
DROP INDEX app.findings_erp_ids_gin;
