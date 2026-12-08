-- 0001 foundation: schema, tenancy context, identity, offices, companies, memberships, grants, audit, jobs/outbox, objects, keys.
-- Executed as invoiceos_owner. Conventions:
--  * tenant_id = office id. Company-scoped tables carry (tenant_id, company_id) and use composite keys/FKs.
--  * Money numeric(18,2) (unknown = NULL, never 0), currency char(3) ISO 4217 upper-case.
--  * Timestamps timestamptz (UTC). Status columns are text with CHECK constraints (readable in audit and exports).
--  * RLS is enabled and FORCED on tenant data in 0007 after all tables exist.

CREATE SCHEMA app AUTHORIZATION invoiceos_owner;
REVOKE ALL ON SCHEMA app FROM PUBLIC;
GRANT USAGE ON SCHEMA app TO invoiceos_app, invoiceos_worker, invoiceos_gw_read, invoiceos_gw_write;

-- ---------------------------------------------------------------------------------------------
-- Request/transaction context. Set ONLY via set_config(..., is_local => true) inside a transaction
-- by the infrastructure layer, so a pooled connection cannot carry another tenant's context.
-- ---------------------------------------------------------------------------------------------
CREATE FUNCTION app.tenant_id() RETURNS uuid LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT nullif(current_setting('app.tenant_id', true), '')::uuid $$;

CREATE FUNCTION app.company_ids() RETURNS uuid[] LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT coalesce(nullif(current_setting('app.company_ids', true), '')::uuid[], '{}'::uuid[]) $$;

CREATE FUNCTION app.user_id() RETURNS uuid LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT nullif(current_setting('app.user_id', true), '')::uuid $$;

CREATE FUNCTION app.actor_kind() RETURNS text LANGUAGE sql STABLE PARALLEL SAFE
AS $$ SELECT coalesce(nullif(current_setting('app.actor_kind', true), ''), 'unknown') $$;

-- ---------------------------------------------------------------------------------------------
-- Identity and tenancy (control plane)
-- ---------------------------------------------------------------------------------------------
CREATE TABLE app.users (
  id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  oidc_issuer     text NOT NULL,
  oidc_subject    text NOT NULL,
  email           text NOT NULL,
  display_name    text NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  disabled_at     timestamptz,
  CONSTRAINT users_identity_uq UNIQUE (oidc_issuer, oidc_subject),
  CONSTRAINT users_email_len CHECK (length(email) BETWEEN 3 AND 320),
  CONSTRAINT users_name_len CHECK (length(display_name) BETWEEN 1 AND 200)
);

CREATE TABLE app.offices (
  id                  uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  name                text NOT NULL CHECK (length(name) BETWEEN 1 AND 200),
  nip                 text CHECK (nip ~ '^[0-9]{10}$'),
  is_demo             boolean NOT NULL DEFAULT false,
  kill_switch         boolean NOT NULL DEFAULT false,
  kill_switch_reason  text,
  created_at          timestamptz NOT NULL DEFAULT now(),
  created_by          uuid NOT NULL REFERENCES app.users(id),
  offboarding_requested_at timestamptz,
  retention_until     date
);

CREATE TABLE app.memberships (
  tenant_id     uuid NOT NULL REFERENCES app.offices(id),
  user_id       uuid NOT NULL REFERENCES app.users(id),
  role          text NOT NULL CHECK (role IN ('Owner','Accountant','Reviewer','ReadOnly','SecurityAdmin','BillingAdmin')),
  status        text NOT NULL DEFAULT 'ACTIVE' CHECK (status IN ('ACTIVE','REVOKED')),
  created_at    timestamptz NOT NULL DEFAULT now(),
  created_by    uuid REFERENCES app.users(id),
  revoked_at    timestamptz,
  revoked_by    uuid REFERENCES app.users(id),
  PRIMARY KEY (tenant_id, user_id),
  CONSTRAINT memberships_revoked_consistent CHECK ((status = 'REVOKED') = (revoked_at IS NOT NULL))
);
CREATE INDEX memberships_user_ix ON app.memberships (user_id) WHERE status = 'ACTIVE';

CREATE TABLE app.invitations (
  tenant_id     uuid NOT NULL REFERENCES app.offices(id),
  id            uuid NOT NULL DEFAULT gen_random_uuid(),
  email         text NOT NULL CHECK (length(email) BETWEEN 3 AND 320),
  role          text NOT NULL CHECK (role IN ('Accountant','Reviewer','ReadOnly','SecurityAdmin','BillingAdmin','Owner')),
  company_grants jsonb NOT NULL DEFAULT '[]'::jsonb,
  token_sha256  bytea NOT NULL,
  expires_at    timestamptz NOT NULL,
  created_by    uuid NOT NULL REFERENCES app.users(id),
  created_at    timestamptz NOT NULL DEFAULT now(),
  accepted_at   timestamptz,
  accepted_by   uuid REFERENCES app.users(id),
  revoked_at    timestamptz,
  PRIMARY KEY (tenant_id, id),
  CONSTRAINT invitations_token_uq UNIQUE (token_sha256)
);

CREATE TABLE app.companies (
  tenant_id     uuid NOT NULL REFERENCES app.offices(id),
  id            uuid NOT NULL DEFAULT gen_random_uuid(),
  name          text NOT NULL CHECK (length(name) BETWEEN 1 AND 300),
  nip           text NOT NULL CHECK (nip ~ '^[0-9]{10}$'),
  is_demo       boolean NOT NULL DEFAULT false,
  kill_switch   boolean NOT NULL DEFAULT false,
  kill_switch_reason text,
  kill_switch_at timestamptz,
  created_at    timestamptz NOT NULL DEFAULT now(),
  created_by    uuid NOT NULL REFERENCES app.users(id),
  archived_at   timestamptz,
  PRIMARY KEY (tenant_id, id),
  CONSTRAINT companies_nip_uq UNIQUE (tenant_id, nip)
);
-- Lookup target for composite FKs: (tenant_id, company_id)
CREATE TABLE app.company_settings (
  tenant_id                 uuid NOT NULL,
  company_id                uuid NOT NULL,
  -- Guard
  recon_amount_tolerance    numeric(18,2) NOT NULL DEFAULT 0 CHECK (recon_amount_tolerance >= 0 AND recon_amount_tolerance <= 1),
  recon_require_posted      boolean NOT NULL DEFAULT false,
  -- Automate (default: everything routes to review)
  automation_enabled        boolean NOT NULL DEFAULT false,
  automation_max_gross      numeric(18,2) NOT NULL DEFAULT 0 CHECK (automation_max_gross >= 0),
  -- Billing: production sends are default OFF and need an explicit customer grant + release flag
  ksef_write_environment    text NOT NULL DEFAULT 'DEMO' CHECK (ksef_write_environment IN ('DEMO','TEST','PROD')),
  production_sends_enabled  boolean NOT NULL DEFAULT false,
  production_sends_granted_by uuid REFERENCES app.users(id),
  production_sends_granted_at timestamptz,
  default_currency          char(3) NOT NULL DEFAULT 'PLN' CHECK (default_currency ~ '^[A-Z]{3}$'),
  -- Intelligence (default off)
  ai_enabled                boolean NOT NULL DEFAULT false,
  ai_mode                   text NOT NULL DEFAULT 'OFF' CHECK (ai_mode IN ('OFF','MOCK_DEMO','PRIVATE')),
  updated_at                timestamptz NOT NULL DEFAULT now(),
  updated_by                uuid REFERENCES app.users(id),
  version                   integer NOT NULL DEFAULT 1,
  PRIMARY KEY (tenant_id, company_id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  CONSTRAINT settings_prod_grant CHECK (NOT production_sends_enabled OR (production_sends_granted_by IS NOT NULL AND ksef_write_environment = 'PROD')),
  CONSTRAINT settings_ai_mode CHECK ((ai_enabled AND ai_mode <> 'OFF') OR (NOT ai_enabled AND ai_mode = 'OFF'))
);

CREATE TABLE app.company_grants (
  tenant_id     uuid NOT NULL,
  company_id    uuid NOT NULL,
  user_id       uuid NOT NULL,
  permissions   bigint NOT NULL CHECK (permissions >= 0),
  granted_by    uuid NOT NULL REFERENCES app.users(id),
  granted_at    timestamptz NOT NULL DEFAULT now(),
  revoked_at    timestamptz,
  revoked_by    uuid REFERENCES app.users(id),
  PRIMARY KEY (tenant_id, company_id, user_id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  FOREIGN KEY (tenant_id, user_id) REFERENCES app.memberships(tenant_id, user_id)
);
CREATE INDEX company_grants_user_ix ON app.company_grants (tenant_id, user_id) WHERE revoked_at IS NULL;

-- ---------------------------------------------------------------------------------------------
-- Audit: append-only, per-tenant hash chain (tamper evidence, not a blockchain). Details are
-- allowlisted metadata only — never document payloads, tokens, NIP lists or bank data.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE app.audit_heads (
  tenant_id   uuid PRIMARY KEY,
  last_seq    bigint NOT NULL,
  last_hash   bytea NOT NULL
);

CREATE TABLE app.audit_log (
  tenant_id     uuid NOT NULL,
  seq           bigint NOT NULL,
  at            timestamptz NOT NULL DEFAULT clock_timestamp(),
  actor_user_id uuid,
  actor_kind    text NOT NULL,
  company_id    uuid,
  action        text NOT NULL CHECK (action ~ '^[a-z][a-z0-9_.]{2,80}$'),
  object_type   text NOT NULL CHECK (length(object_type) <= 60),
  object_id     text CHECK (length(object_id) <= 200),
  details       jsonb NOT NULL DEFAULT '{}'::jsonb CHECK (octet_length(details::text) <= 4096),
  prev_hash     bytea NOT NULL,
  hash          bytea NOT NULL,
  PRIMARY KEY (tenant_id, seq)
);
CREATE INDEX audit_company_ix ON app.audit_log (tenant_id, company_id, at DESC);

CREATE FUNCTION app.audit_canonical(a app.audit_log) RETURNS bytea LANGUAGE sql IMMUTABLE
AS $$
  SELECT convert_to(concat_ws('|', a.tenant_id::text, a.seq::text, to_char(a.at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
         coalesce(a.actor_user_id::text, '-'), a.actor_kind, coalesce(a.company_id::text, '-'), a.action, a.object_type,
         coalesce(a.object_id, '-'), a.details::text), 'UTF8')
$$;

CREATE FUNCTION app.audit_chain() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE
  h app.audit_heads;
BEGIN
  IF NEW.tenant_id IS NULL THEN RAISE EXCEPTION 'audit tenant required'; END IF;
  INSERT INTO app.audit_heads AS ah (tenant_id, last_seq, last_hash) VALUES (NEW.tenant_id, 0, '\x00'::bytea)
    ON CONFLICT (tenant_id) DO NOTHING;
  SELECT * INTO h FROM app.audit_heads WHERE tenant_id = NEW.tenant_id FOR UPDATE;
  NEW.seq := h.last_seq + 1;
  NEW.at := clock_timestamp();
  NEW.prev_hash := h.last_hash;
  NEW.hash := sha256(h.last_hash || app.audit_canonical(NEW));
  UPDATE app.audit_heads SET last_seq = NEW.seq, last_hash = NEW.hash WHERE tenant_id = NEW.tenant_id;
  RETURN NEW;
END $$;
CREATE TRIGGER audit_chain_bi BEFORE INSERT ON app.audit_log FOR EACH ROW EXECUTE FUNCTION app.audit_chain();

CREATE FUNCTION app.reject_mutation() RETURNS trigger LANGUAGE plpgsql
AS $$ BEGIN RAISE EXCEPTION 'append-only table %: % rejected', TG_TABLE_NAME, TG_OP USING ERRCODE = 'insufficient_privilege'; END $$;
CREATE TRIGGER audit_no_update BEFORE UPDATE OR DELETE ON app.audit_log FOR EACH ROW EXECUTE FUNCTION app.reject_mutation();
CREATE TRIGGER audit_no_truncate BEFORE TRUNCATE ON app.audit_log FOR EACH STATEMENT EXECUTE FUNCTION app.reject_mutation();

-- Convenience writer used by application code and SECURITY DEFINER functions.
CREATE FUNCTION app.audit(p_action text, p_object_type text, p_object_id text, p_company_id uuid, p_details jsonb)
RETURNS void LANGUAGE sql
AS $$
  INSERT INTO app.audit_log (tenant_id, actor_user_id, actor_kind, company_id, action, object_type, object_id, details, prev_hash, hash)
  VALUES (app.tenant_id(), app.user_id(), app.actor_kind(), p_company_id, p_action, p_object_type, p_object_id, coalesce(p_details, '{}'::jsonb), '\x'::bytea, '\x'::bytea)
$$;

-- Recomputes the chain; returns the first broken sequence number or NULL when intact. Runs under the caller's RLS.
CREATE FUNCTION app.audit_verify(p_tenant uuid) RETURNS bigint LANGUAGE plpgsql STABLE
AS $$
DECLARE
  prev bytea := '\x00'::bytea;
  expected_seq bigint := 1;
  a app.audit_log;
BEGIN
  FOR a IN SELECT * FROM app.audit_log WHERE tenant_id = p_tenant ORDER BY seq LOOP
    IF a.seq <> expected_seq OR a.prev_hash <> prev OR a.hash <> sha256(prev || app.audit_canonical(a)) THEN
      RETURN a.seq;
    END IF;
    prev := a.hash;
    expected_seq := expected_seq + 1;
  END LOOP;
  RETURN NULL;
END $$;

-- ---------------------------------------------------------------------------------------------
-- Encryption keys (envelope): per-tenant data keys wrapped by a master key held in KMS / local key file.
-- The database never holds an unwrapped key.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE app.tenant_keys (
  tenant_id     uuid NOT NULL REFERENCES app.offices(id),
  key_id        uuid NOT NULL DEFAULT gen_random_uuid(),
  wrapped_key   bytea NOT NULL,
  master_key_ref text NOT NULL,
  status        text NOT NULL DEFAULT 'ACTIVE' CHECK (status IN ('ACTIVE','DECRYPT_ONLY','DESTROYED')),
  created_at    timestamptz NOT NULL DEFAULT now(),
  rotated_at    timestamptz,
  PRIMARY KEY (tenant_id, key_id)
);
CREATE UNIQUE INDEX tenant_keys_one_active ON app.tenant_keys (tenant_id) WHERE status = 'ACTIVE';

-- Private object storage metadata. Bytes live in encrypted object storage under t/{tenant}/c/{company}/{id}.
CREATE TABLE app.objects (
  tenant_id     uuid NOT NULL,
  company_id    uuid NOT NULL,
  id            uuid NOT NULL DEFAULT gen_random_uuid(),
  kind          text NOT NULL CHECK (kind IN ('KSEF_XML','KSEF_PACKAGE','MANUAL_XML','ERP_FILE','ERP_MANIFEST','BANK_FILE','ORDER_CSV',
                                              'INVOICE_XML','UPO','EXPORT','POSTING_CONFIRMATION','PDF')),
  sha256        bytea NOT NULL CHECK (octet_length(sha256) = 32),
  size_bytes    bigint NOT NULL CHECK (size_bytes >= 0),
  content_type  text NOT NULL,
  storage_key   text NOT NULL,
  key_id        uuid NOT NULL,
  created_at    timestamptz NOT NULL DEFAULT now(),
  created_by    uuid,
  legal_hold    boolean NOT NULL DEFAULT false,
  retention_until date,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  FOREIGN KEY (tenant_id, key_id) REFERENCES app.tenant_keys(tenant_id, key_id),
  CONSTRAINT objects_storage_key_uq UNIQUE (storage_key)
);
CREATE INDEX objects_sha_ix ON app.objects (tenant_id, company_id, sha256);

-- ---------------------------------------------------------------------------------------------
-- Jobs = transactional outbox. Inserted in the same transaction as the business state that requires them.
-- Claimed with lease + monotonically increasing fencing token; fair per-company scheduling.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE app.jobs (
  id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id       uuid NOT NULL,
  company_id      uuid,
  kind            text NOT NULL CHECK (kind ~ '^[a-z][a-z0-9_.]{2,60}$'),
  payload         jsonb NOT NULL DEFAULT '{}'::jsonb CHECK (octet_length(payload::text) <= 16384),
  idempotency_key text NOT NULL CHECK (length(idempotency_key) BETWEEN 1 AND 200),
  status          text NOT NULL DEFAULT 'QUEUED' CHECK (status IN ('QUEUED','RUNNING','SUCCEEDED','FAILED','CANCELLED','DEAD')),
  priority        smallint NOT NULL DEFAULT 0,
  run_after       timestamptz NOT NULL DEFAULT now(),
  attempts        integer NOT NULL DEFAULT 0,
  max_attempts    integer NOT NULL DEFAULT 8 CHECK (max_attempts BETWEEN 1 AND 100),
  lease_owner     text,
  lease_expires_at timestamptz,
  fencing_token   bigint NOT NULL DEFAULT 0,
  requested_by    uuid,
  connection_id   uuid,
  connection_epoch integer,
  last_error_code text CHECK (length(last_error_code) <= 100),
  result          jsonb CHECK (result IS NULL OR octet_length(result::text) <= 16384),
  created_at      timestamptz NOT NULL DEFAULT now(),
  started_at      timestamptz,
  finished_at     timestamptz,
  CONSTRAINT jobs_idem_uq UNIQUE (tenant_id, kind, idempotency_key),
  FOREIGN KEY (tenant_id) REFERENCES app.offices(id),
  CONSTRAINT jobs_lease_consistent CHECK ((status = 'RUNNING') = (lease_expires_at IS NOT NULL))
);
CREATE INDEX jobs_ready_ix ON app.jobs (run_after, priority DESC) WHERE status = 'QUEUED';
CREATE INDEX jobs_running_ix ON app.jobs (lease_expires_at) WHERE status = 'RUNNING';
CREATE INDEX jobs_company_ix ON app.jobs (tenant_id, company_id, created_at DESC);

-- Per-company fairness bookkeeping (last time a company was served).
CREATE TABLE app.job_fairness (
  tenant_id     uuid NOT NULL,
  company_key   uuid NOT NULL, -- company_id, or tenant_id for office-level jobs
  last_claimed_at timestamptz NOT NULL DEFAULT '-infinity',
  PRIMARY KEY (tenant_id, company_key)
);

-- Kinds that must not run concurrently for the same company+connection (e.g. KSeF sync cursors).
CREATE TABLE app.job_kind_limits (
  kind            text PRIMARY KEY,
  max_per_company integer NOT NULL CHECK (max_per_company >= 1),
  lease_seconds   integer NOT NULL DEFAULT 300 CHECK (lease_seconds BETWEEN 10 AND 3600)
);
