-- 0015 ASP.NET Core Data Protection key ring. Executed as invoiceos_owner.
-- Session cookies and antiforgery tokens are protected with keys from this ring, so every API instance (and every restart)
-- must see the same keys. System table (not tenant data): the API role may read and append; nobody may update or delete through
-- the application roles. Each row's XML holds the key wrapped with the platform master key (envelope AES-256-GCM); the plaintext
-- key material is never stored here.
CREATE TABLE app.dataprotection_keys (
  id            uuid PRIMARY KEY,
  friendly_name text NOT NULL CHECK (length(friendly_name) BETWEEN 1 AND 200),
  xml           text NOT NULL CHECK (length(xml) BETWEEN 1 AND 65536),
  created_at    timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE app.dataprotection_keys ENABLE ROW LEVEL SECURITY;
CREATE POLICY dataprotection_keys_read ON app.dataprotection_keys FOR SELECT TO invoiceos_app USING (true);
CREATE POLICY dataprotection_keys_append ON app.dataprotection_keys FOR INSERT TO invoiceos_app WITH CHECK (true);
REVOKE ALL ON app.dataprotection_keys FROM PUBLIC;
GRANT SELECT, INSERT ON app.dataprotection_keys TO invoiceos_app;
