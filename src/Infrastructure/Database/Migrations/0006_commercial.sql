-- 0006 commercial: subscription state (no card data), payment-provider webhook inbox (idempotent, signature-verified),
-- monthly usage, aggregate-only product telemetry, onboarding checklist, authorized data exports.

CREATE TABLE app.subscriptions (
  tenant_id       uuid PRIMARY KEY REFERENCES app.offices(id),
  plan_code       text NOT NULL CHECK (plan_code IN ('START','BIURO','BIURO_PLUS')),
  status          text NOT NULL CHECK (status IN ('Trialing','Active','PastDue','Canceled','Expired')),
  trial_ends_at   timestamptz,
  current_period_end timestamptz,
  provider        text NOT NULL DEFAULT 'NONE' CHECK (provider IN ('NONE','DEMO','STRIPE')),
  provider_customer_ref text,
  provider_subscription_ref text,
  last_event_at   timestamptz,
  updated_at      timestamptz NOT NULL DEFAULT now(),
  version         integer NOT NULL DEFAULT 1
);

-- Webhook inbox: unique per provider event id => duplicate deliveries are no-ops. Only a payload hash and allowlisted
-- fields are stored; card data never reaches InvoiceOS (hosted checkout).
CREATE TABLE app.payment_webhook_events (
  provider        text NOT NULL,
  event_id        text NOT NULL CHECK (length(event_id) <= 255),
  event_type      text NOT NULL CHECK (length(event_type) <= 100),
  tenant_id       uuid,
  payload_sha256  text NOT NULL,
  signature_valid boolean NOT NULL,
  received_at     timestamptz NOT NULL DEFAULT now(),
  processed_at    timestamptz,
  outcome         text CHECK (outcome IN ('APPLIED','IGNORED','REJECTED','STALE')),
  PRIMARY KEY (provider, event_id)
);

CREATE TABLE app.usage_monthly (
  tenant_id       uuid NOT NULL REFERENCES app.offices(id),
  month           char(7) NOT NULL CHECK (month ~ '^[0-9]{4}-[0-9]{2}$'),
  documents_ingested bigint NOT NULL DEFAULT 0,
  invoices_issued bigint NOT NULL DEFAULT 0,
  recon_runs      bigint NOT NULL DEFAULT 0,
  active_companies integer NOT NULL DEFAULT 0,
  updated_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, month)
);

-- Aggregate telemetry: day + metric + count only. No tenant, user, NIP, amounts or free text.
CREATE TABLE app.telemetry_daily (
  day             date NOT NULL,
  metric          text NOT NULL CHECK (metric IN ('office_created','trial_started','first_company','first_sync','first_recon',
                                                  'first_invoice','subscription_activated','weekly_active_office','support_request')),
  count           bigint NOT NULL DEFAULT 0,
  PRIMARY KEY (day, metric)
);

CREATE TABLE app.onboarding_steps (
  tenant_id       uuid NOT NULL REFERENCES app.offices(id),
  step            text NOT NULL CHECK (step IN ('office','invite_team','company','connection','first_import','first_recon','rules','billing_series','plan')),
  completed_at    timestamptz NOT NULL DEFAULT now(),
  completed_by    uuid,
  PRIMARY KEY (tenant_id, step)
);

-- Authorized per-company exports (documents, findings, month-end, offboarding). The audit log is streamed, not stored. Download requires the same authorization
-- as the data plus an unexpired, single-tenant object reference.
CREATE TABLE app.data_exports (
  tenant_id       uuid NOT NULL REFERENCES app.offices(id),
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  company_id      uuid NOT NULL,
  kind            text NOT NULL CHECK (kind IN ('DOCUMENTS_CSV','FINDINGS_CSV','MONTH_END','OFFBOARDING','INVOICE_XML_ZIP')),
  status          text NOT NULL DEFAULT 'QUEUED' CHECK (status IN ('QUEUED','RUNNING','READY','FAILED','EXPIRED')),
  parameters      jsonb NOT NULL DEFAULT '{}'::jsonb,
  object_id       uuid,
  row_count       bigint,
  requested_by    uuid NOT NULL,
  requested_at    timestamptz NOT NULL DEFAULT now(),
  ready_at        timestamptz,
  expires_at      timestamptz,
  error_code      text,
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  FOREIGN KEY (tenant_id, company_id, object_id) REFERENCES app.objects(tenant_id, company_id, id)
);
CREATE INDEX data_exports_recent_ix ON app.data_exports (tenant_id, company_id, requested_at DESC);
