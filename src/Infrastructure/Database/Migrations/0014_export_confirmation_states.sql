-- 0014 export confirmation states. Executed as invoiceos_owner.
-- An ERP export is CONFIRMATION_IMPORTED only when every proposal it contains has an ERP outcome (posted or rejected).
-- An export with outcomes for only some of its proposals is PARTIALLY_CONFIRMED, so a partly confirmed file can no longer
-- look complete.

ALTER TABLE app.erp_exports DROP CONSTRAINT erp_exports_status_check;
ALTER TABLE app.erp_exports ADD CONSTRAINT erp_exports_status_check
  CHECK (status IN ('GENERATED','DOWNLOADED','PARTIALLY_CONFIRMED','CONFIRMATION_IMPORTED'));

-- Earlier versions set CONFIRMATION_IMPORTED after a single confirmed proposal; correct any such export.
UPDATE app.erp_exports e SET status = 'PARTIALLY_CONFIRMED'
WHERE e.status = 'CONFIRMATION_IMPORTED'
  AND EXISTS (SELECT 1 FROM app.posting_proposals p
              WHERE p.tenant_id = e.tenant_id AND p.company_id = e.company_id AND p.export_id = e.id AND p.status = 'EXPORTED');
