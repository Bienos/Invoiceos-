-- Run as invoiceos_app (runtime role). RLS + audit chain checks.
\set ON_ERROR_STOP on
\pset footer off
-- 1. No tenant context: every tenant table must look empty.
SELECT 'no_context' AS check, (SELECT count(*) FROM app.documents) AS documents, (SELECT count(*) FROM app.companies) AS companies,
       (SELECT count(*) FROM app.audit_log) AS audit_log, (SELECT count(*) FROM app.offices) AS offices, (SELECT count(*) FROM app.jobs) AS jobs;
-- 2. Tenant A context: sees only its own rows; audit chain verifies (NULL = intact).
BEGIN;
SELECT set_config('app.tenant_id', '0193f000-0000-7000-8000-00000000000a', true), set_config('app.company_ids', '{0193f000-0000-7000-8000-0000000000a1}', true),
       set_config('app.office_scope', 'on', true) \gset dummy_
SELECT 'tenant_a' AS check, (SELECT count(*) FROM app.documents) AS documents, (SELECT count(*) FROM app.audit_log) AS audit_log,
       app.audit_verify('0193f000-0000-7000-8000-00000000000a') AS first_broken_seq_a,
       (SELECT count(*) FROM app.documents WHERE tenant_id = '0193f000-0000-7000-8000-00000000000b') AS tenant_b_docs_visible;
COMMIT;
-- 3. Tenant B context.
BEGIN;
SELECT set_config('app.tenant_id', '0193f000-0000-7000-8000-00000000000b', true), set_config('app.company_ids', '{0193f000-0000-7000-8000-0000000000b1}', true),
       set_config('app.office_scope', 'on', true) \gset dummy_
SELECT 'tenant_b' AS check, (SELECT count(*) FROM app.documents) AS documents, (SELECT count(*) FROM app.audit_log) AS audit_log,
       app.audit_verify('0193f000-0000-7000-8000-00000000000b') AS first_broken_seq_b;
COMMIT;
-- 4. Spoofed company id inside tenant A context (company of tenant B): still invisible.
BEGIN;
SELECT set_config('app.tenant_id', '0193f000-0000-7000-8000-00000000000a', true), set_config('app.company_ids', '{0193f000-0000-7000-8000-0000000000b1}', true) \gset dummy_
SELECT 'spoofed_company' AS check, (SELECT count(*) FROM app.documents) AS documents;
COMMIT;
