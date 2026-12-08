-- 0009 workflow additions: typed approval payloads, document→finding lookups, posting confirmation evidence.

-- Approval payload: the exact requested change (e.g. rule-set mode, automation policy values). The subject hash covers the payload,
-- so a decision always refers to the precise content that was requested.
ALTER TABLE app.approvals ADD COLUMN payload jsonb NOT NULL DEFAULT '{}'::jsonb;

-- Document detail / list lookups of findings by record id (array containment, GIN).
CREATE INDEX findings_ksef_ids_gin ON app.findings USING gin (ksef_record_ids);
CREATE INDEX findings_erp_ids_gin ON app.findings USING gin (erp_record_ids);

-- External posting confirmation evidence (from the ERP confirmation file), never inferred.
ALTER TABLE app.posting_proposals ADD COLUMN erp_reference text CHECK (length(erp_reference) <= 200);
ALTER TABLE app.posting_proposals ADD COLUMN confirmed_at timestamptz;
ALTER TABLE app.posting_proposals ADD COLUMN confirmation_import_id uuid;

-- AI suggestion: document version of the suggestion input and accepted-by provenance.
CREATE INDEX ai_suggestions_pending_ix ON app.ai_suggestions (tenant_id, company_id, review_status, created_at DESC);

-- Seller data for FA(3) issuance (company master data; NIP and name come from app.companies).
ALTER TABLE app.company_settings ADD COLUMN seller_address_line1 text CHECK (length(seller_address_line1) <= 512);
ALTER TABLE app.company_settings ADD COLUMN seller_address_line2 text CHECK (length(seller_address_line2) <= 512);
ALTER TABLE app.company_settings ADD COLUMN seller_bank_account text CHECK (seller_bank_account ~ '^[A-Z]{2}[0-9A-Z]{13,32}$|^[0-9]{26}$');

-- Offline issuance evidence: the official outage declaration the invoice relied on and the computed deadline basis.
ALTER TABLE app.invoices ADD COLUMN offline_basis text CHECK (length(offline_basis) <= 100);
ALTER TABLE app.invoices ADD COLUMN outage_declaration_id uuid REFERENCES app.outage_declarations(id);

INSERT INTO app.job_kind_limits (kind, max_per_company, lease_seconds) VALUES
  ('import.posting_confirmation', 1, 900),
  ('ai.suggest', 1, 600)
ON CONFLICT (kind) DO NOTHING;
