-- 0034: backfill the activation milestones added in 0033 (first_sync, first_invoice) for offices that reached them before 0033,
-- without counting them. Otherwise every such office would be counted as "first" at its next synchronisation or accepted invoice,
-- inflating the activation counters of the day the upgrade is deployed. The trigger is disabled only inside this migration's
-- transaction. The migration runs as invoiceos_owner, which FORCE ROW LEVEL SECURITY hides these tenant tables from (no owner read
-- policy exists, deliberately); FORCE is lifted for this transaction only and restored before commit (DDL is transactional).

ALTER TABLE app.onboarding_steps DISABLE TRIGGER onboarding_steps_telemetry;
ALTER TABLE app.ksef_export_runs NO FORCE ROW LEVEL SECURITY;
ALTER TABLE app.invoices NO FORCE ROW LEVEL SECURITY;

INSERT INTO app.onboarding_steps (tenant_id, step, completed_at)
SELECT tenant_id, 'first_sync', min(completed_at) FROM app.ksef_export_runs
WHERE status = 'PERSISTED' AND completed_at IS NOT NULL GROUP BY tenant_id
ON CONFLICT DO NOTHING;

INSERT INTO app.onboarding_steps (tenant_id, step, completed_at)
SELECT tenant_id, 'first_invoice', min(coalesce(accepted_at, updated_at)) FROM app.invoices
WHERE status = 'Accepted' GROUP BY tenant_id
ON CONFLICT DO NOTHING;

ALTER TABLE app.invoices FORCE ROW LEVEL SECURITY;
ALTER TABLE app.ksef_export_runs FORCE ROW LEVEL SECURITY;
ALTER TABLE app.onboarding_steps ENABLE TRIGGER onboarding_steps_telemetry;
