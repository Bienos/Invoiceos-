\pset footer off
SELECT (SELECT count(*) FROM invoiceos_meta.schema_migrations) AS migrations,
       (SELECT max(version) FROM invoiceos_meta.schema_migrations) AS max_version,
       (SELECT md5(string_agg(version || ':' || sha256 || ':' || applied_at::text, ',' ORDER BY version)) FROM invoiceos_meta.schema_migrations) AS migrations_fingerprint,
       (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'app') AS app_relations,
       to_regclass('app.drill_should_not_exist') AS drill_table,
       (SELECT count(*) FROM information_schema.columns WHERE table_schema = 'app' AND table_name = 'companies' AND column_name = 'drill_should_not_exist') AS drill_column,
       (SELECT count(*) FROM app.job_kind_limits) AS job_kind_limits;
