-- After restore, as invoiceos_app: the chain continues from the restored head and immutability triggers are active.
\pset footer off
BEGIN;
SELECT set_config('app.tenant_id', '0193f000-0000-7000-8000-00000000000a', true), set_config('app.company_ids', '{0193f000-0000-7000-8000-0000000000a1}', true),
       set_config('app.office_scope', 'on', true), set_config('app.actor_kind', 'user', true) \gset dummy_
SELECT app.audit('drill.post_restore', 'company', '0193f000-0000-7000-8000-0000000000a1', '0193f000-0000-7000-8000-0000000000a1'::uuid, '{"phase":"after_restore"}'::jsonb);
SELECT max(seq) AS last_seq_after_append, app.audit_verify('0193f000-0000-7000-8000-00000000000a') AS first_broken_seq FROM app.audit_log;
COMMIT;
BEGIN;
SELECT set_config('app.tenant_id', '0193f000-0000-7000-8000-00000000000a', true), set_config('app.company_ids', '{0193f000-0000-7000-8000-0000000000a1}', true) \gset dummy_
UPDATE app.documents SET gross_total = 0 WHERE ksef_number = 'DRILL-A-1';
ROLLBACK;
BEGIN;
SELECT set_config('app.tenant_id', '0193f000-0000-7000-8000-00000000000a', true), set_config('app.company_ids', '{0193f000-0000-7000-8000-0000000000a1}', true) \gset dummy_
UPDATE app.audit_log SET action = 'x.y.z' WHERE seq = 1;
ROLLBACK;
