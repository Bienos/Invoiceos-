-- 0003 guard: reconciliation runs, findings with independent statuses, append-only finding events (comments,
-- assignment, decisions), bank statements/transactions, payment match proposals and links, month-end reports.

CREATE TABLE app.recon_runs (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  period_from     date NOT NULL,
  period_to       date NOT NULL,
  erp_snapshot_id uuid,
  ksef_coverage   text NOT NULL,
  erp_coverage    text NOT NULL,
  rule_version    text NOT NULL,
  policy          jsonb NOT NULL,
  result_hash     text NOT NULL,
  denominator     jsonb NOT NULL,
  findings_count  integer NOT NULL,
  status          text NOT NULL DEFAULT 'COMPLETED' CHECK (status IN ('COMPLETED','FAILED')),
  created_by      uuid,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  CONSTRAINT recon_period CHECK (period_from <= period_to)
);
CREATE INDEX recon_runs_recent_ix ON app.recon_runs (tenant_id, company_id, created_at DESC);

-- One row per stable issue key. Match / comparison / posting / coverage / review statuses are independent columns.
CREATE TABLE app.findings (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  issue_key       text NOT NULL CHECK (length(issue_key) BETWEEN 8 AND 128),
  module          text NOT NULL DEFAULT 'RECON' CHECK (module IN ('RECON','BANK','BILLING','SYNC','RULES')),
  code            text NOT NULL,
  severity        text NOT NULL CHECK (severity IN ('Info','Low','Medium','High')),
  match_status    text NOT NULL,
  comparison_status text NOT NULL,
  posting_status  text NOT NULL,
  coverage_status text NOT NULL,
  review_status   text NOT NULL DEFAULT 'OPEN' CHECK (review_status IN ('OPEN','IN_REVIEW','RESOLVED','ACCEPTED','REOPENED','OBSOLETE')),
  reason_code     text NOT NULL,
  period_from     date,
  period_to       date,
  evidence_hash   text NOT NULL,
  evidence        jsonb NOT NULL,
  ksef_record_ids text[] NOT NULL DEFAULT '{}',
  erp_record_ids  text[] NOT NULL DEFAULT '{}',
  amount_delta    numeric(18,2),
  currency        char(3),
  assigned_to     uuid,
  first_seen_run  uuid NOT NULL,
  last_seen_run   uuid NOT NULL,
  resolved_by     uuid,
  resolved_at     timestamptz,
  resolution_code text,
  resolved_evidence_hash text,
  created_at      timestamptz NOT NULL DEFAULT now(),
  updated_at      timestamptz NOT NULL DEFAULT now(),
  version         integer NOT NULL DEFAULT 1,
  PRIMARY KEY (tenant_id, company_id, id),
  CONSTRAINT findings_issue_uq UNIQUE (tenant_id, company_id, issue_key),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  CONSTRAINT findings_resolution CHECK ((review_status IN ('RESOLVED','ACCEPTED')) = (resolved_at IS NOT NULL))
);
CREATE INDEX findings_inbox_ix ON app.findings (tenant_id, company_id, review_status, severity, updated_at DESC);
CREATE INDEX findings_assignee_ix ON app.findings (tenant_id, assigned_to, review_status) WHERE assigned_to IS NOT NULL;
CREATE INDEX findings_open_ix ON app.findings (tenant_id, review_status, updated_at DESC) WHERE review_status IN ('OPEN','IN_REVIEW','REOPENED');

-- Append-only event log for findings (assignment, comment, status change, reopen). Comments are user text: shown only
-- inside the tenant, never logged or exported to telemetry.
CREATE TABLE app.finding_events (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  finding_id      uuid NOT NULL,
  kind            text NOT NULL CHECK (kind IN ('CREATED','ASSIGNED','UNASSIGNED','COMMENT','STATUS','REOPENED_EVIDENCE_CHANGED','EVIDENCE_UPDATED','OBSOLETED','BULK')),
  actor_user_id   uuid,
  from_status     text,
  to_status       text,
  reason_code     text,
  comment         text CHECK (length(comment) <= 4000),
  evidence_hash   text,
  run_id          uuid,
  at              timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, finding_id) REFERENCES app.findings(tenant_id, company_id, id)
);
CREATE INDEX finding_events_ix ON app.finding_events (tenant_id, company_id, finding_id, at);
CREATE TRIGGER finding_events_append_only BEFORE UPDATE OR DELETE ON app.finding_events FOR EACH ROW EXECUTE FUNCTION app.reject_mutation();

CREATE TABLE app.bank_statements (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  snapshot_id     uuid NOT NULL,
  format          text NOT NULL,
  account_iban_masked text,
  account_iban_sha256 bytea,
  transaction_count integer NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, snapshot_id) REFERENCES app.source_snapshots(tenant_id, company_id, id)
);

CREATE TABLE app.bank_transactions (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  statement_id    uuid NOT NULL,
  bank_ref        text NOT NULL CHECK (length(bank_ref) <= 200),
  booking_date    date NOT NULL,
  amount          numeric(18,2) NOT NULL,
  currency        char(3) NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
  counterparty_name text,
  counterparty_account_masked text,
  remittance_text text CHECK (length(remittance_text) <= 1000),
  is_reversal     boolean NOT NULL DEFAULT false,
  match_status    text NOT NULL DEFAULT 'UNMATCHED' CHECK (match_status IN ('UNMATCHED','PROPOSED','NEEDS_REVIEW','CONFIRMED','REJECTED','NO_CANDIDATE')),
  match_reason    text,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, statement_id) REFERENCES app.bank_statements(tenant_id, company_id, id),
  CONSTRAINT bank_tx_ref_uq UNIQUE (tenant_id, company_id, bank_ref, booking_date, amount, currency)
);
CREATE INDEX bank_tx_list_ix ON app.bank_transactions (tenant_id, company_id, booking_date DESC, id);
CREATE INDEX bank_tx_status_ix ON app.bank_transactions (tenant_id, company_id, match_status);

-- Allocation of a bank transaction to a document (receivable/payable). Proposed by matcher, confirmed by a human.
-- No payment is ever initiated by InvoiceOS.
CREATE TABLE app.payment_links (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  transaction_id  uuid NOT NULL,
  document_id     uuid NOT NULL,
  allocated_amount numeric(18,2) NOT NULL,
  basis           text NOT NULL,
  status          text NOT NULL DEFAULT 'PROPOSED' CHECK (status IN ('PROPOSED','CONFIRMED','REJECTED')),
  decided_by      uuid,
  decided_at      timestamptz,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, transaction_id) REFERENCES app.bank_transactions(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, document_id) REFERENCES app.documents(tenant_id, company_id, id),
  CONSTRAINT payment_link_uq UNIQUE (tenant_id, company_id, transaction_id, document_id)
);
CREATE INDEX payment_links_doc_ix ON app.payment_links (tenant_id, company_id, document_id) WHERE status <> 'REJECTED';

CREATE TABLE app.month_end_reports (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  period          char(7) NOT NULL CHECK (period ~ '^[0-9]{4}-[0-9]{2}$'),
  readiness       text NOT NULL CHECK (readiness IN ('READY','NOT_READY','UNKNOWN')),
  report          jsonb NOT NULL,
  report_hash     text NOT NULL,
  export_object_id uuid,
  created_by      uuid,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id)
);
CREATE INDEX month_end_ix ON app.month_end_reports (tenant_id, company_id, period, created_at DESC);
