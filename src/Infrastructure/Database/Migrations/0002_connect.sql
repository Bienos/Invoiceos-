-- 0002 connect: connections + revocation epochs, gateway-only credentials, source snapshots/coverage,
-- immutable originals and normalized documents with field provenance, KSeF sync cursors/runs, import jobs.

CREATE TABLE app.connections (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  kind            text NOT NULL CHECK (kind IN ('KSEF_READ','KSEF_WRITE','ERP_NEUTRAL','BANK_FILE','ERP_VENDOR')),
  environment     text NOT NULL CHECK (environment IN ('DEMO','TEST','PROD')),
  status          text NOT NULL DEFAULT 'PENDING' CHECK (status IN ('PENDING','ACTIVE','EXPIRED','REVOKED','ERROR','UNSUPPORTED')),
  status_reason   text CHECK (length(status_reason) <= 200),
  revocation_epoch integer NOT NULL DEFAULT 1,
  display_name    text NOT NULL CHECK (length(display_name) BETWEEN 1 AND 200),
  -- KSeF context (company NIP for the session), never a secret
  context_nip     text CHECK (context_nip ~ '^[0-9]{10}$'),
  auth_method     text CHECK (auth_method IN ('DEMO','KSEF_TOKEN','CERTIFICATE')),
  credential_ref  text,               -- opaque reference; secret bytes only in connection_secrets (gateway-only)
  credential_fingerprint text,       -- non-secret fingerprint for display (e.g. certificate thumbprint prefix)
  expires_at      timestamptz,
  granted_by      uuid REFERENCES app.users(id),
  granted_at      timestamptz,
  revoked_by      uuid REFERENCES app.users(id),
  revoked_at      timestamptz,
  last_success_at timestamptz,
  last_error_code text,
  created_at      timestamptz NOT NULL DEFAULT now(),
  created_by      uuid NOT NULL REFERENCES app.users(id),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  CONSTRAINT connections_revoked CHECK ((status = 'REVOKED') = (revoked_at IS NOT NULL)),
  CONSTRAINT connections_demo_only_demo CHECK (environment <> 'DEMO' OR auth_method IS NULL OR auth_method = 'DEMO')
);
CREATE UNIQUE INDEX connections_one_active_kind ON app.connections (tenant_id, company_id, kind, environment) WHERE status IN ('PENDING','ACTIVE');

-- Ciphertext of KSeF credentials. Encrypted by the gateway process with a gateway-held key (never by the API).
-- No runtime role has table privileges; access only through gateway SECURITY DEFINER functions (0007).
CREATE TABLE app.connection_secrets (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  connection_id   uuid NOT NULL,
  purpose         text NOT NULL CHECK (purpose IN ('KSEF_READ','KSEF_WRITE')),
  key_ref         text NOT NULL,
  ciphertext      bytea NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, connection_id),
  FOREIGN KEY (tenant_id, company_id, connection_id) REFERENCES app.connections(tenant_id, company_id, id)
);

-- A source snapshot is one acquisition from one source with explicit coverage (what period/direction/states it covers
-- and whether it is complete). Unknown coverage is never treated as complete.
CREATE TABLE app.source_snapshots (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  source          text NOT NULL CHECK (source IN ('KSEF','MANUAL_XML','ERP','BANK','BILLING')),
  connection_id   uuid,
  period_from     date,
  period_to       date,
  directions      text[] NOT NULL DEFAULT '{}',
  posting_states  text[] NOT NULL DEFAULT '{}',
  coverage_status text NOT NULL DEFAULT 'UNKNOWN' CHECK (coverage_status IN ('UNKNOWN','COMPLETE','INCOMPLETE','STALE','NOT_IN_SCOPE')),
  coverage_reason text CHECK (length(coverage_reason) <= 300),
  record_count    bigint,
  declared_count  bigint,
  original_object_id uuid,
  manifest_object_id uuid,
  manifest        jsonb,
  source_system   text CHECK (length(source_system) <= 100),
  created_at      timestamptz NOT NULL DEFAULT now(),
  created_by      uuid,
  completed_at    timestamptz,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  FOREIGN KEY (tenant_id, company_id, original_object_id) REFERENCES app.objects(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, manifest_object_id) REFERENCES app.objects(tenant_id, company_id, id),
  CONSTRAINT snapshot_period CHECK (period_from IS NULL OR period_to IS NULL OR period_from <= period_to)
);
CREATE INDEX snapshots_period_ix ON app.source_snapshots (tenant_id, company_id, source, period_to DESC);

-- Immutable normalized document. Original bytes in objects; original_sha256 is the source hash.
-- Field values are typed columns for search plus the full provenance-carrying normalized JSON.
CREATE TABLE app.documents (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  source          text NOT NULL CHECK (source IN ('KSEF','MANUAL_XML','ERP','BILLING')),
  snapshot_id     uuid NOT NULL,
  original_object_id uuid,
  original_sha256 bytea NOT NULL CHECK (octet_length(original_sha256) = 32),
  external_id     text CHECK (length(external_id) <= 200),         -- ERP record id / KSeF number
  ksef_number     text CHECK (length(ksef_number) <= 64),
  invoice_number  text CHECK (length(invoice_number) <= 256),
  document_type   text CHECK (length(document_type) <= 20),
  direction       text NOT NULL CHECK (direction IN ('UNKNOWN','OUTGOING','INCOMING','THIRD_PARTY')),
  issuer_nip      text,
  issuer_name     text,
  buyer_nip       text,
  buyer_name      text,
  issue_date      date,
  currency        char(3) CHECK (currency ~ '^[A-Z]{3}$'),
  net_total       numeric(18,2),
  vat_total       numeric(18,2),
  gross_total     numeric(18,2),
  gross_status    text NOT NULL CHECK (gross_status IN ('PRESENT','MISSING','INVALID','DERIVED','NOT_APPLICABLE')),
  posting_state   text NOT NULL DEFAULT 'UNKNOWN' CHECK (posting_state IN ('UNKNOWN','BUFFER','POSTED')),
  out_of_ksef_scope boolean NOT NULL DEFAULT false,
  corrected_ksef_numbers text[] NOT NULL DEFAULT '{}',
  schema_version  text NOT NULL,
  parser_version  text NOT NULL,
  normalized      jsonb NOT NULL,
  is_demo         boolean NOT NULL DEFAULT false,
  ingested_at     timestamptz NOT NULL DEFAULT now(),
  ksef_acquired_at timestamptz,             -- KSeF permanent-storage date, when known
  legal_hold      boolean NOT NULL DEFAULT false,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, snapshot_id) REFERENCES app.source_snapshots(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, original_object_id) REFERENCES app.objects(tenant_id, company_id, id),
  CONSTRAINT documents_gross_status CHECK ((gross_total IS NULL) = (gross_status IN ('MISSING','INVALID','NOT_APPLICABLE')))
);
-- One KSeF document per KSeF number per company; manual/ERP originals deduplicated by source hash within a snapshot scope.
CREATE UNIQUE INDEX documents_ksef_uq ON app.documents (tenant_id, company_id, ksef_number) WHERE source = 'KSEF';
CREATE UNIQUE INDEX documents_manual_uq ON app.documents (tenant_id, company_id, original_sha256) WHERE source = 'MANUAL_XML';
CREATE UNIQUE INDEX documents_erp_uq ON app.documents (tenant_id, company_id, snapshot_id, external_id) WHERE source = 'ERP';
CREATE INDEX documents_list_ix ON app.documents (tenant_id, company_id, issue_date DESC NULLS LAST, id);
CREATE INDEX documents_ingested_ix ON app.documents (tenant_id, company_id, ingested_at DESC, id);
CREATE INDEX documents_number_ix ON app.documents (tenant_id, company_id, lower(invoice_number));
CREATE INDEX documents_ksefno_ix ON app.documents (tenant_id, company_id, ksef_number) WHERE ksef_number IS NOT NULL;
CREATE INDEX documents_issuer_ix ON app.documents (tenant_id, company_id, issuer_nip);
CREATE INDEX documents_snapshot_ix ON app.documents (tenant_id, company_id, snapshot_id);

-- Original values are never overwritten: only legal_hold may change (by retention administration).
CREATE FUNCTION app.documents_immutable() RETURNS trigger LANGUAGE plpgsql
AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    RAISE EXCEPTION 'documents are immutable; deletion only via retention procedure' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF (to_jsonb(NEW) - 'legal_hold') IS DISTINCT FROM (to_jsonb(OLD) - 'legal_hold') THEN
    RAISE EXCEPTION 'documents are immutable (only legal_hold may change)' USING ERRCODE = 'insufficient_privilege';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER documents_immutable_bu BEFORE UPDATE OR DELETE ON app.documents FOR EACH ROW EXECUTE FUNCTION app.documents_immutable();

CREATE FUNCTION app.objects_immutable() RETURNS trigger LANGUAGE plpgsql
AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    RAISE EXCEPTION 'objects are immutable; deletion only via retention procedure' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF (to_jsonb(NEW) - 'legal_hold' - 'retention_until') IS DISTINCT FROM (to_jsonb(OLD) - 'legal_hold' - 'retention_until') THEN
    RAISE EXCEPTION 'objects are immutable' USING ERRCODE = 'insufficient_privilege';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER objects_immutable_bu BEFORE UPDATE OR DELETE ON app.objects FOR EACH ROW EXECUTE FUNCTION app.objects_immutable();

-- KSeF incremental sync (HWM) cursor per connection and subject type. Advanced only after the package's documents are
-- persisted in the same transaction (crash before checkpoint => replay, dedupe by KSeF number).
CREATE TABLE app.ksef_sync_cursors (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  connection_id   uuid NOT NULL,
  subject_type    text NOT NULL CHECK (subject_type IN ('Subject1','Subject2','Subject3','SubjectAuthorized')),
  continuation_point timestamptz NOT NULL,
  last_hwm        timestamptz,
  complete_up_to  timestamptz,
  version         bigint NOT NULL DEFAULT 0,
  last_run_at     timestamptz,
  next_allowed_at timestamptz,  -- respects official rate limits / minimum interval
  updated_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, connection_id, subject_type),
  FOREIGN KEY (tenant_id, company_id, connection_id) REFERENCES app.connections(tenant_id, company_id, id)
);

CREATE TABLE app.ksef_export_runs (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  connection_id   uuid NOT NULL,
  connection_epoch integer NOT NULL,
  subject_type    text NOT NULL,
  window_from     timestamptz NOT NULL,
  window_to       timestamptz,
  reference_number text CHECK (length(reference_number) <= 100),
  status          text NOT NULL DEFAULT 'REQUESTED' CHECK (status IN ('REQUESTED','PROCESSING','DOWNLOADED','PERSISTED','FAILED','UNKNOWN')),
  is_truncated    boolean,
  invoice_count   integer,
  package_parts   integer,
  snapshot_id     uuid,
  error_code      text CHECK (length(error_code) <= 100),
  job_id          uuid,
  created_at      timestamptz NOT NULL DEFAULT now(),
  completed_at    timestamptz,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, connection_id) REFERENCES app.connections(tenant_id, company_id, id)
);
CREATE INDEX ksef_runs_recent_ix ON app.ksef_export_runs (tenant_id, company_id, created_at DESC);

-- User-visible import jobs (manual XML, ERP, bank, orders) with streaming results summary.
CREATE TABLE app.import_jobs (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  kind            text NOT NULL CHECK (kind IN ('MANUAL_XML','ERP_NEUTRAL','BANK_CAMT053','BANK_CSV','ORDERS_CSV','POSTING_CONFIRMATION')),
  status          text NOT NULL DEFAULT 'QUEUED' CHECK (status IN ('QUEUED','RUNNING','COMPLETED','COMPLETED_WITH_REJECTIONS','FAILED')),
  file_object_id  uuid NOT NULL,
  manifest_object_id uuid,
  snapshot_id     uuid,
  rows_read       bigint,
  rows_accepted   bigint,
  rows_rejected   bigint,
  rejections      jsonb NOT NULL DEFAULT '[]'::jsonb,   -- row number + code + column only, never values
  error_code      text,
  created_by      uuid NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  finished_at     timestamptz,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, file_object_id) REFERENCES app.objects(tenant_id, company_id, id)
);
CREATE INDEX import_jobs_recent_ix ON app.import_jobs (tenant_id, company_id, created_at DESC);
