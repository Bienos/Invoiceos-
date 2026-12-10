-- Privacy finding: bank_statements.account_iban_sha256 was an unsalted SHA-256 of the statement's IBAN. IBANs have little entropy
-- (country, bank code, checksum), so the hash could be reversed by enumeration, and nothing ever read it. Data minimisation: the
-- column is dropped (with every stored value); the masked IBAN (account_iban_masked) remains for display.
ALTER TABLE app.bank_statements DROP COLUMN account_iban_sha256;
