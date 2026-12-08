-- 0005 billing: customers, catalog, numbering series with atomic counters, recurring schedules with idempotent occurrences,
-- invoices + immutable versions + approval bound to XML hash, KSeF sessions, submission attempts (unknown outcome is a state),
-- UPO, corrections linked to originals, official outage declarations (reference data).

CREATE TABLE app.customers (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  name            text NOT NULL CHECK (length(name) BETWEEN 1 AND 512),
  nip             text CHECK (nip ~ '^[0-9]{10}$'),
  country_code    char(2) NOT NULL DEFAULT 'PL' CHECK (country_code ~ '^[A-Z]{2}$'),
  address_line1   text NOT NULL CHECK (length(address_line1) BETWEEN 1 AND 512),
  address_line2   text CHECK (length(address_line2) <= 512),
  email           text CHECK (length(email) <= 320),
  external_ref    text CHECK (length(external_ref) <= 100),
  active          boolean NOT NULL DEFAULT true,
  created_at      timestamptz NOT NULL DEFAULT now(),
  updated_at      timestamptz NOT NULL DEFAULT now(),
  version         integer NOT NULL DEFAULT 1,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id)
);
CREATE UNIQUE INDEX customers_extref_uq ON app.customers (tenant_id, company_id, external_ref) WHERE external_ref IS NOT NULL;
CREATE INDEX customers_name_ix ON app.customers (tenant_id, company_id, lower(name));

CREATE TABLE app.catalog_items (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  sku             text CHECK (length(sku) <= 100),
  name            text NOT NULL CHECK (length(name) BETWEEN 1 AND 512),
  unit            text NOT NULL CHECK (length(unit) BETWEEN 1 AND 20),
  unit_net_price  numeric(22,8) NOT NULL CHECK (unit_net_price >= 0),
  vat_rate_code   text NOT NULL,
  active          boolean NOT NULL DEFAULT true,
  created_at      timestamptz NOT NULL DEFAULT now(),
  version         integer NOT NULL DEFAULT 1,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id)
);
CREATE UNIQUE INDEX catalog_sku_uq ON app.catalog_items (tenant_id, company_id, sku) WHERE sku IS NOT NULL;

CREATE TABLE app.number_series (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  name            text NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
  pattern         text NOT NULL CHECK (length(pattern) BETWEEN 5 AND 100),
  reset_policy    text NOT NULL CHECK (reset_policy IN ('Never','Yearly','Monthly')),
  kind            text NOT NULL DEFAULT 'Vat' CHECK (kind IN ('Vat','Correction')),
  active          boolean NOT NULL DEFAULT true,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  CONSTRAINT series_name_uq UNIQUE (tenant_id, company_id, name),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id)
);

-- Counter row locked FOR UPDATE inside the same transaction that assigns the number; gaps only on rollback-free paths
-- are impossible because the number is persisted with the invoice in that transaction.
CREATE TABLE app.number_series_counters (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  series_id       uuid NOT NULL,
  period_key      text NOT NULL,
  last_value      bigint NOT NULL DEFAULT 0 CHECK (last_value >= 0),
  PRIMARY KEY (tenant_id, company_id, series_id, period_key),
  FOREIGN KEY (tenant_id, company_id, series_id) REFERENCES app.number_series(tenant_id, company_id, id)
);

CREATE TABLE app.invoices (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  kind            text NOT NULL CHECK (kind IN ('Vat','Correction')),
  status          text NOT NULL DEFAULT 'Draft' CHECK (status IN ('Draft','Validated','Approved','Queued','Submitting','SubmittedUnknown',
                                                                  'Submitted','Accepted','Rejected','Failed','Cancelled','OfflineIssued')),
  current_version integer NOT NULL DEFAULT 1,
  series_id       uuid,
  number          text CHECK (length(number) <= 256),
  customer_id     uuid,
  issue_date      date,
  currency        char(3) NOT NULL DEFAULT 'PLN' CHECK (currency ~ '^[A-Z]{3}$'),
  gross_total     numeric(18,2),
  issuance_mode   text NOT NULL DEFAULT 'Online' CHECK (issuance_mode IN ('Online','Offline24','OfflineUnavailability','Emergency')),
  offline_deadline date,
  correction_of_invoice_id uuid,
  source          text NOT NULL DEFAULT 'MANUAL' CHECK (source IN ('MANUAL','RECURRING','ORDER_CSV')),
  source_key      text,
  ksef_number     text,
  ksef_environment text CHECK (ksef_environment IN ('DEMO','TEST','PROD')),
  upo_object_id   uuid,
  accepted_at     timestamptz,
  created_by      uuid NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  updated_at      timestamptz NOT NULL DEFAULT now(),
  row_version     integer NOT NULL DEFAULT 1,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  FOREIGN KEY (tenant_id, company_id, series_id) REFERENCES app.number_series(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, customer_id) REFERENCES app.customers(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, correction_of_invoice_id) REFERENCES app.invoices(tenant_id, company_id, id),
  CONSTRAINT invoices_correction_link CHECK ((kind = 'Correction') = (correction_of_invoice_id IS NOT NULL)),
  CONSTRAINT invoices_accepted_has_number CHECK (status <> 'Accepted' OR ksef_number IS NOT NULL)
);
CREATE UNIQUE INDEX invoices_number_uq ON app.invoices (tenant_id, company_id, number) WHERE number IS NOT NULL;
CREATE UNIQUE INDEX invoices_source_key_uq ON app.invoices (tenant_id, company_id, source, source_key) WHERE source_key IS NOT NULL;
CREATE UNIQUE INDEX invoices_ksef_uq ON app.invoices (tenant_id, company_id, ksef_number) WHERE ksef_number IS NOT NULL;
CREATE INDEX invoices_list_ix ON app.invoices (tenant_id, company_id, created_at DESC, id);
CREATE INDEX invoices_status_ix ON app.invoices (tenant_id, company_id, status);

-- Immutable versions: every edit creates a new version; the approved version + XML hash is what gets submitted.
CREATE TABLE app.invoice_versions (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  invoice_id      uuid NOT NULL,
  version         integer NOT NULL CHECK (version >= 1),
  draft           jsonb NOT NULL,
  totals          jsonb,
  xml_object_id   uuid,
  xml_sha256      text,
  schema_valid    boolean,
  validation_issues jsonb NOT NULL DEFAULT '[]'::jsonb,
  tax_rule_version text,
  rounding_policy_id text,
  created_by      uuid NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, invoice_id, version),
  FOREIGN KEY (tenant_id, company_id, invoice_id) REFERENCES app.invoices(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, xml_object_id) REFERENCES app.objects(tenant_id, company_id, id)
);
CREATE TRIGGER invoice_versions_append_only BEFORE UPDATE OR DELETE ON app.invoice_versions FOR EACH ROW EXECUTE FUNCTION app.reject_mutation();

CREATE TABLE app.invoice_approvals (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  invoice_id      uuid NOT NULL,
  version         integer NOT NULL,
  xml_sha256      text NOT NULL,
  approved_by     uuid NOT NULL,
  approved_at     timestamptz NOT NULL DEFAULT now(),
  invalidated_at  timestamptz,
  invalidation_reason text,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, invoice_id, version) REFERENCES app.invoice_versions(tenant_id, company_id, invoice_id, version)
);
CREATE UNIQUE INDEX invoice_approval_current ON app.invoice_approvals (tenant_id, company_id, invoice_id) WHERE invalidated_at IS NULL;

CREATE TABLE app.ksef_sessions (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  connection_id   uuid NOT NULL,
  environment     text NOT NULL CHECK (environment IN ('DEMO','TEST','PROD')),
  kind            text NOT NULL CHECK (kind IN ('INTERACTIVE','BATCH')),
  reference_number text,
  status          text NOT NULL DEFAULT 'OPENING' CHECK (status IN ('OPENING','OPEN','CLOSING','CLOSED','PROCESSED','FAILED','UNKNOWN')),
  status_code     integer,
  document_count  integer NOT NULL DEFAULT 0,
  upo_object_id   uuid,
  opened_at       timestamptz,
  closed_at       timestamptz,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, connection_id) REFERENCES app.connections(tenant_id, company_id, id)
);
CREATE UNIQUE INDEX ksef_sessions_ref_uq ON app.ksef_sessions (tenant_id, company_id, environment, reference_number) WHERE reference_number IS NOT NULL;

-- Each send attempt. idempotency_key binds (invoice, approved version, xml hash): the same approved content cannot be sent twice
-- concurrently; after an unknown outcome a new attempt is allowed only after reconciliation proved absence.
CREATE TABLE app.submission_attempts (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  invoice_id      uuid NOT NULL,
  version         integer NOT NULL,
  xml_sha256      text NOT NULL,
  attempt_no      integer NOT NULL CHECK (attempt_no >= 1),
  session_id      uuid,
  state           text NOT NULL CHECK (state IN ('Submitting','SubmittedUnknown','Submitted','Accepted','Rejected','Failed','ProvedAbsent')),
  element_reference text,
  ksef_number     text,
  status_code     integer,
  status_description text CHECK (length(status_description) <= 500),
  outcome_known   boolean NOT NULL DEFAULT false,
  reconciliation_note text CHECK (length(reconciliation_note) <= 500),
  job_id          uuid,
  fencing_token   bigint,
  started_at      timestamptz NOT NULL DEFAULT now(),
  finished_at     timestamptz,
  PRIMARY KEY (tenant_id, company_id, id),
  CONSTRAINT submission_attempt_uq UNIQUE (tenant_id, company_id, invoice_id, attempt_no),
  FOREIGN KEY (tenant_id, company_id, invoice_id, version) REFERENCES app.invoice_versions(tenant_id, company_id, invoice_id, version),
  FOREIGN KEY (tenant_id, company_id, session_id) REFERENCES app.ksef_sessions(tenant_id, company_id, id)
);
-- At most one attempt in a non-final/unknown state per invoice.
CREATE UNIQUE INDEX submission_one_open ON app.submission_attempts (tenant_id, company_id, invoice_id)
  WHERE state IN ('Submitting','SubmittedUnknown','Submitted');

CREATE TABLE app.recurring_schedules (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  name            text NOT NULL CHECK (length(name) BETWEEN 1 AND 200),
  customer_id     uuid NOT NULL,
  series_id       uuid NOT NULL,
  frequency       text NOT NULL CHECK (frequency IN ('Monthly','Quarterly','Yearly')),
  day_of_month    integer NOT NULL CHECK (day_of_month BETWEEN 1 AND 28),
  start_date      date NOT NULL,
  end_date        date,
  template        jsonb NOT NULL,
  active          boolean NOT NULL DEFAULT true,
  created_by      uuid NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, customer_id) REFERENCES app.customers(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, series_id) REFERENCES app.number_series(tenant_id, company_id, id)
);

CREATE TABLE app.recurring_occurrences (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  schedule_id     uuid NOT NULL,
  occurrence_date date NOT NULL,
  idempotency_key text NOT NULL,
  invoice_id      uuid NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, schedule_id, occurrence_date),
  CONSTRAINT recurring_idem_uq UNIQUE (tenant_id, company_id, idempotency_key),
  FOREIGN KEY (tenant_id, company_id, schedule_id) REFERENCES app.recurring_schedules(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, invoice_id) REFERENCES app.invoices(tenant_id, company_id, id)
);

-- Official KSeF unavailability / failure announcements (MF BIP / KSeF status). Provider-maintained reference data;
-- every row cites its official reference and must be entered by a provider operator (not tenants).
CREATE TABLE app.outage_declarations (
  id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  mode            text NOT NULL CHECK (mode IN ('OfflineUnavailability','Emergency')),
  start_date      date NOT NULL,
  end_date        date,
  total_failure   boolean NOT NULL DEFAULT false,
  official_reference text NOT NULL CHECK (length(official_reference) BETWEEN 3 AND 500),
  environment     text NOT NULL CHECK (environment IN ('DEMO','TEST','PROD')),
  entered_by      text NOT NULL,
  entered_at      timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT outage_dates CHECK (end_date IS NULL OR end_date >= start_date)
);
