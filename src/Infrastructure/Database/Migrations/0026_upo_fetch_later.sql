-- UPO fetch-later (BUILD_STATUS gap): when KSeF accepts an invoice but the UPO is not yet downloadable, the worker retries the
-- download with back-off (job kind ksef.fetch_upo). One running fetch per company at a time.
INSERT INTO app.job_kind_limits (kind, max_per_company, lease_seconds) VALUES ('ksef.fetch_upo', 1, 300)
ON CONFLICT (kind) DO NOTHING;
