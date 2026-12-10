-- InvoiceOS database role bootstrap. Executed once per environment by an administrative identity
-- (local: container superuser; AWS: the RDS master user from Secrets Manager, in the deploy pipeline only).
-- Passwords are supplied as transaction-local settings by the bootstrapper and never stored in this file.
-- Runtime roles are LOGIN, NOSUPERUSER, NOBYPASSRLS, NOCREATEROLE, NOCREATEDB. Only invoiceos_owner owns objects.
DO $bootstrap$
DECLARE
  r record;
  pwd text;
BEGIN
  FOR r IN SELECT * FROM (VALUES
      ('invoiceos_owner',    'bootstrap.owner_password'),
      ('invoiceos_app',      'bootstrap.app_password'),
      ('invoiceos_worker',   'bootstrap.worker_password'),
      ('invoiceos_gw_read',  'bootstrap.gw_read_password'),
      ('invoiceos_gw_write', 'bootstrap.gw_write_password'),
      ('invoiceos_sim',      'bootstrap.sim_password')) AS t(role_name, setting_name)
  LOOP
    pwd := current_setting(r.setting_name, true);
    IF pwd IS NULL OR length(pwd) < 16 THEN
      RAISE EXCEPTION 'password for % missing or shorter than 16 characters', r.role_name;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = r.role_name) THEN
      EXECUTE format('CREATE ROLE %I LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOINHERIT PASSWORD %L', r.role_name, pwd);
    ELSE
      EXECUTE format('ALTER ROLE %I LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOINHERIT PASSWORD %L', r.role_name, pwd);
    END IF;
  END LOOP;
  -- Runtime sessions must never hang on locks or leave idle transactions open.
  ALTER ROLE invoiceos_app SET statement_timeout = '30s';
  ALTER ROLE invoiceos_app SET idle_in_transaction_session_timeout = '60s';
  ALTER ROLE invoiceos_worker SET statement_timeout = '300s';
  ALTER ROLE invoiceos_worker SET idle_in_transaction_session_timeout = '120s';
  ALTER ROLE invoiceos_gw_read SET statement_timeout = '10s';
  ALTER ROLE invoiceos_gw_write SET statement_timeout = '10s';
  EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', current_database());
  EXECUTE format('GRANT CONNECT ON DATABASE %I TO invoiceos_owner, invoiceos_app, invoiceos_worker, invoiceos_gw_read, invoiceos_gw_write, invoiceos_sim', current_database());
  EXECUTE format('GRANT CREATE ON DATABASE %I TO invoiceos_owner', current_database());
  REVOKE CREATE ON SCHEMA public FROM PUBLIC;

  -- Optional backup identity (runbook §2.1): pg_dump of FORCE-RLS tables needs BYPASSRLS, and must never need a superuser. Read-only:
  -- member of pg_read_all_data, every transaction read-only, no ownership, no DDL. Created only when a backup password is supplied.
  pwd := current_setting('bootstrap.backup_password', true);
  IF coalesce(pwd, '') <> '' THEN
    IF length(pwd) < 16 THEN RAISE EXCEPTION 'password for invoiceos_backup shorter than 16 characters'; END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'invoiceos_backup') THEN
      EXECUTE format('CREATE ROLE invoiceos_backup LOGIN NOSUPERUSER BYPASSRLS NOCREATEROLE NOCREATEDB INHERIT PASSWORD %L', pwd);
    ELSE
      EXECUTE format('ALTER ROLE invoiceos_backup LOGIN NOSUPERUSER BYPASSRLS NOCREATEROLE NOCREATEDB INHERIT PASSWORD %L', pwd);
    END IF;
    GRANT pg_read_all_data TO invoiceos_backup;
    ALTER ROLE invoiceos_backup SET default_transaction_read_only = on;
    ALTER ROLE invoiceos_backup SET statement_timeout = 0;
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO invoiceos_backup', current_database());
  END IF;
END
$bootstrap$;
