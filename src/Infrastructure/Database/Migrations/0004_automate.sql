-- 0004 automate: approved chart of accounts (versioned), typed rule sets with version/approval/effective date/mode,
-- simulations, generic two-person approvals, posting proposals, ERP buffer exports + external posting confirmations,
-- AI suggestions (non-authoritative).

CREATE TABLE app.chart_versions (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  version         integer NOT NULL CHECK (version >= 1),
  status          text NOT NULL DEFAULT 'DRAFT' CHECK (status IN ('DRAFT','APPROVED','RETIRED')),
  source          text NOT NULL CHECK (source IN ('MANUAL','IMPORT_CSV')),
  content_hash    text NOT NULL,
  created_by      uuid NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  approved_by     uuid,
  approved_at     timestamptz,
  PRIMARY KEY (tenant_id, company_id, id),
  CONSTRAINT chart_version_uq UNIQUE (tenant_id, company_id, version),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  CONSTRAINT chart_two_person CHECK (approved_by IS NULL OR approved_by <> created_by),
  CONSTRAINT chart_approved CHECK ((status = 'DRAFT') OR approved_at IS NOT NULL)
);
CREATE UNIQUE INDEX chart_one_approved ON app.chart_versions (tenant_id, company_id) WHERE status = 'APPROVED';

CREATE TABLE app.chart_accounts (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  chart_version_id uuid NOT NULL,
  code            text NOT NULL CHECK (code ~ '^[0-9A-Za-z][0-9A-Za-z\-./]{0,39}$'),
  name            text NOT NULL CHECK (length(name) BETWEEN 1 AND 200),
  active          boolean NOT NULL DEFAULT true,
  PRIMARY KEY (tenant_id, company_id, chart_version_id, code),
  FOREIGN KEY (tenant_id, company_id, chart_version_id) REFERENCES app.chart_versions(tenant_id, company_id, id)
);

CREATE TABLE app.rule_sets (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  version         integer NOT NULL CHECK (version >= 1),
  status          text NOT NULL DEFAULT 'DRAFT' CHECK (status IN ('DRAFT','PENDING_APPROVAL','APPROVED','ACTIVE','SHADOW','RETIRED','REJECTED')),
  content         jsonb NOT NULL,
  content_hash    text NOT NULL,
  chart_version_id uuid NOT NULL,
  effective_from  date,
  previous_version_id uuid,
  simulation_id   uuid,
  notes           text CHECK (length(notes) <= 2000),
  created_by      uuid NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  submitted_at    timestamptz,
  approved_by     uuid,
  approved_at     timestamptz,
  activated_at    timestamptz,
  retired_at      timestamptz,
  PRIMARY KEY (tenant_id, company_id, id),
  CONSTRAINT rule_set_version_uq UNIQUE (tenant_id, company_id, version),
  FOREIGN KEY (tenant_id, company_id, chart_version_id) REFERENCES app.chart_versions(tenant_id, company_id, id),
  CONSTRAINT rule_two_person CHECK (approved_by IS NULL OR approved_by <> created_by),
  CONSTRAINT rule_approved_before_use CHECK (status NOT IN ('APPROVED','ACTIVE','SHADOW') OR approved_by IS NOT NULL)
);
CREATE UNIQUE INDEX rule_sets_one_active ON app.rule_sets (tenant_id, company_id) WHERE status = 'ACTIVE';
CREATE UNIQUE INDEX rule_sets_one_shadow ON app.rule_sets (tenant_id, company_id) WHERE status = 'SHADOW';

-- Approved content is frozen.
CREATE FUNCTION app.rule_sets_freeze() RETURNS trigger LANGUAGE plpgsql
AS $$
BEGIN
  IF OLD.status <> 'DRAFT' AND (NEW.content IS DISTINCT FROM OLD.content OR NEW.content_hash IS DISTINCT FROM OLD.content_hash
      OR NEW.chart_version_id IS DISTINCT FROM OLD.chart_version_id) THEN
    RAISE EXCEPTION 'rule set % is frozen after submission', OLD.id USING ERRCODE = 'insufficient_privilege';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER rule_sets_freeze_bu BEFORE UPDATE ON app.rule_sets FOR EACH ROW EXECUTE FUNCTION app.rule_sets_freeze();

CREATE TABLE app.rule_simulations (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  rule_set_id     uuid NOT NULL,
  baseline_rule_set_id uuid,
  period_from     date,
  period_to       date,
  report          jsonb NOT NULL,
  report_hash     text NOT NULL,
  items           integer NOT NULL,
  changed         integer NOT NULL,
  created_by      uuid,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, rule_set_id) REFERENCES app.rule_sets(tenant_id, company_id, id)
);

-- Generic approval record for risky operations (rule activation/rollback, bulk posting approval, automation policy,
-- production send grant). Requester and decider must differ (two-person rule).
CREATE TABLE app.approvals (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  subject_type    text NOT NULL CHECK (subject_type IN ('RULE_SET','RULE_ROLLBACK','CHART','POSTING_BATCH','AUTOMATION_POLICY','PRODUCTION_SENDS','INVOICE_BATCH')),
  subject_id      uuid NOT NULL,
  subject_hash    text NOT NULL,
  status          text NOT NULL DEFAULT 'PENDING' CHECK (status IN ('PENDING','APPROVED','REJECTED','STALE','CANCELLED')),
  requested_by    uuid NOT NULL,
  requested_at    timestamptz NOT NULL DEFAULT now(),
  decided_by      uuid,
  decided_at      timestamptz,
  reason          text CHECK (length(reason) <= 1000),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id) REFERENCES app.companies(tenant_id, id),
  CONSTRAINT approvals_two_person CHECK (decided_by IS NULL OR decided_by <> requested_by)
);
CREATE INDEX approvals_queue_ix ON app.approvals (tenant_id, company_id, status, requested_at);

CREATE TABLE app.posting_proposals (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  document_id     uuid NOT NULL,
  rule_set_id     uuid NOT NULL,
  rule_key        text,
  mode            text NOT NULL CHECK (mode IN ('ACTIVE','SHADOW')),
  outcome         text NOT NULL CHECK (outcome IN ('Proposal','Conflict','NoMatch','ValidationFailed')),
  reason_code     text NOT NULL,
  lines           jsonb NOT NULL DEFAULT '[]'::jsonb,
  proposal_hash   text NOT NULL,
  status          text NOT NULL DEFAULT 'NEEDS_REVIEW' CHECK (status IN ('NEEDS_REVIEW','APPROVED','AUTO_APPROVED','REJECTED','EXPORTED','POSTING_CONFIRMED','POSTING_REJECTED','SUPERSEDED')),
  policy_decision text,
  decided_by      uuid,
  decided_at      timestamptz,
  approval_hash   text,
  export_id       uuid,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, document_id) REFERENCES app.documents(tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, rule_set_id) REFERENCES app.rule_sets(tenant_id, company_id, id),
  CONSTRAINT posting_shadow_never_approved CHECK (mode = 'ACTIVE' OR status IN ('NEEDS_REVIEW','SUPERSEDED')),
  CONSTRAINT posting_approved_hash CHECK (status NOT IN ('APPROVED','AUTO_APPROVED','EXPORTED','POSTING_CONFIRMED') OR approval_hash = proposal_hash)
);
CREATE UNIQUE INDEX posting_one_current ON app.posting_proposals (tenant_id, company_id, document_id, mode) WHERE status <> 'SUPERSEDED';
CREATE INDEX posting_queue_ix ON app.posting_proposals (tenant_id, company_id, status, created_at);

-- ERP buffer export files (neutral format) and the external posting confirmation evidence. No direct ERP DB writes.
CREATE TABLE app.erp_exports (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  format          text NOT NULL CHECK (format IN ('invoiceos.posting-neutral/1')),
  object_id       uuid NOT NULL,
  proposal_count  integer NOT NULL,
  content_sha256  text NOT NULL,
  status          text NOT NULL DEFAULT 'GENERATED' CHECK (status IN ('GENERATED','DOWNLOADED','CONFIRMATION_IMPORTED')),
  confirmation_import_id uuid,
  created_by      uuid NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, object_id) REFERENCES app.objects(tenant_id, company_id, id)
);

CREATE TABLE app.ai_suggestions (
  tenant_id       uuid NOT NULL,
  company_id      uuid NOT NULL,
  id              uuid NOT NULL DEFAULT gen_random_uuid(),
  document_id     uuid NOT NULL,
  model_id        text NOT NULL,
  model_mode      text NOT NULL CHECK (model_mode IN ('MOCK_DEMO','PRIVATE')),
  verdict         text NOT NULL CHECK (verdict IN ('Valid','Abstained','Rejected')),
  reason_code     text NOT NULL,
  account_code    text,
  category        text,
  confidence      numeric(5,4),
  input_hash      text NOT NULL,
  review_status   text NOT NULL DEFAULT 'PENDING' CHECK (review_status IN ('PENDING','ACCEPTED','REJECTED')),
  reviewed_by     uuid,
  reviewed_at     timestamptz,
  created_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, company_id, id),
  FOREIGN KEY (tenant_id, company_id, document_id) REFERENCES app.documents(tenant_id, company_id, id)
);
CREATE INDEX ai_suggestions_doc_ix ON app.ai_suggestions (tenant_id, company_id, document_id);
