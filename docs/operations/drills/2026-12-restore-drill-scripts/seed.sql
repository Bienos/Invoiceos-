-- Synthetic drill dataset. Runs as invoiceos_app (runtime role, NOBYPASSRLS). NIPs use the synthetic 99 prefix. No real data.
\set ON_ERROR_STOP on
-- identities (SECURITY DEFINER entry point, no tenant context yet)
SELECT user_id AS u1 FROM app.upsert_user('https://idp.drill/realms/synthetic', 'drill-sub-1', 'drill1@example.test', 'Drill User 1') \gset
SELECT user_id AS u2 FROM app.upsert_user('https://idp.drill/realms/synthetic', 'drill-sub-2', 'drill2@example.test', 'Drill User 2') \gset
-- offices: wrapped_key is 32 random bytes (synthetic placeholder; this drill does not exercise object decryption)
SELECT app.create_office('0193f000-0000-7000-8000-00000000000a', :'u1', 'Biuro DRILL A [DEMO]', NULL, true, 'BIURO', 14,
       decode(md5(random()::text) || md5(random()::text), 'hex'), 'local:drill') AS t1 \gset
SELECT app.create_office('0193f000-0000-7000-8000-00000000000b', :'u2', 'Biuro DRILL B [DEMO]', NULL, true, 'BIURO', 14,
       decode(md5(random()::text) || md5(random()::text), 'hex'), 'local:drill') AS t2 \gset

-- tenant A: one transaction with transaction-local context (same mechanism as Db.ApplyContextAsync)
BEGIN;
SELECT set_config('app.tenant_id', :'t1', true), set_config('app.company_ids', '{0193f000-0000-7000-8000-0000000000a1}', true),
       set_config('app.user_id', :'u1', true), set_config('app.actor_kind', 'user', true), set_config('app.office_scope', 'on', true) \gset dummy_
INSERT INTO app.companies (tenant_id, id, name, nip, is_demo, created_by) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000a1', 'Firma DRILL A1 [DEMO]', '9900000017', true, :'u1');
INSERT INTO app.company_settings (tenant_id, company_id) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000a1');
INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000a1', :'u1', 16383, :'u1');
INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, coverage_status) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000a1', '0193f000-0000-7000-8000-00000000a5a1', 'KSEF', 'COMPLETE');
INSERT INTO app.documents (tenant_id, company_id, source, snapshot_id, original_sha256, ksef_number, direction, gross_total, gross_status, schema_version, parser_version, normalized, currency, is_demo)
SELECT app.tenant_id(), '0193f000-0000-7000-8000-0000000000a1', 'KSEF', '0193f000-0000-7000-8000-00000000a5a1', sha256(convert_to('DRILL-A-' || g, 'UTF8')),
       'DRILL-A-' || g, 'INCOMING', (g * 10.01)::numeric(18,2), 'PRESENT', 'FA(3)', 'drill', '{}'::jsonb, 'PLN', true FROM generate_series(1, 250) g;
SELECT count(*) AS audit_a FROM (SELECT app.audit('drill.event', 'company', '0193f000-0000-7000-8000-0000000000a1', '0193f000-0000-7000-8000-0000000000a1'::uuid, jsonb_build_object('n', g)) FROM generate_series(1, 25) g) x;
INSERT INTO app.jobs (tenant_id, company_id, kind, idempotency_key) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000a1', 'recon.run', 'drill-1');
COMMIT;

-- tenant B
BEGIN;
SELECT set_config('app.tenant_id', :'t2', true), set_config('app.company_ids', '{0193f000-0000-7000-8000-0000000000b1}', true),
       set_config('app.user_id', :'u2', true), set_config('app.actor_kind', 'user', true), set_config('app.office_scope', 'on', true) \gset dummy_
INSERT INTO app.companies (tenant_id, id, name, nip, is_demo, created_by) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000b1', 'Firma DRILL B1 [DEMO]', '9900000025', true, :'u2');
INSERT INTO app.company_settings (tenant_id, company_id) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000b1');
INSERT INTO app.company_grants (tenant_id, company_id, user_id, permissions, granted_by) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000b1', :'u2', 16383, :'u2');
INSERT INTO app.source_snapshots (tenant_id, company_id, id, source, coverage_status) VALUES (app.tenant_id(), '0193f000-0000-7000-8000-0000000000b1', '0193f000-0000-7000-8000-00000000b5b1', 'KSEF', 'COMPLETE');
INSERT INTO app.documents (tenant_id, company_id, source, snapshot_id, original_sha256, ksef_number, direction, gross_total, gross_status, schema_version, parser_version, normalized, currency, is_demo)
SELECT app.tenant_id(), '0193f000-0000-7000-8000-0000000000b1', 'KSEF', '0193f000-0000-7000-8000-00000000b5b1', sha256(convert_to('DRILL-B-' || g, 'UTF8')),
       'DRILL-B-' || g, 'INCOMING', (g * 3.33)::numeric(18,2), 'PRESENT', 'FA(3)', 'drill', '{}'::jsonb, 'PLN', true FROM generate_series(1, 150) g;
SELECT count(*) AS audit_b FROM (SELECT app.audit('drill.event', 'company', '0193f000-0000-7000-8000-0000000000b1', '0193f000-0000-7000-8000-0000000000b1'::uuid, jsonb_build_object('n', g)) FROM generate_series(1, 15) g) x;
COMMIT;
