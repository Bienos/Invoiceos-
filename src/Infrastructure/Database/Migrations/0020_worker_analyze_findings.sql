-- Reconciliation writes up to hundreds of thousands of findings for one company in one transaction. Rows of
-- app.finding_events and app.finding_document_links reference findings by (tenant_id, company_id, id), and each
-- foreign-key check is a query on app.findings. When the table has no statistics for the company (new database, or a
-- company not yet seen by ANALYZE), every candidate index is estimated at one row and the planner may serve the check
-- with an index whose prefix is only (tenant_id, company_id), filtering on id: each check then scans all of the
-- company's findings, which makes the merge quadratic (measured: 5 000-row chunks growing from 1.6 s to 10.5 s; a
-- 100 000-finding run exceeded the worker statement timeout). The worker therefore refreshes the statistics inside the
-- merge transaction after the first chunk (ANALYZE counts the transaction's own new rows), which needs MAINTAIN
-- (PostgreSQL 17). pg_stats does not expose RLS-protected tables to non-bypass roles, so no cross-tenant values leak.
GRANT MAINTAIN ON app.findings TO invoiceos_worker;
