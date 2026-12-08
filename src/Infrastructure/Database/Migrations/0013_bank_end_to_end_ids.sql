-- 0013 bank end-to-end ids and full remittance text. Executed as invoiceos_owner.
--  * end_to_end_ids: camt.053 TxDtls/Refs/EndToEndId values of the entry (all transaction details of a batch-booked entry, in document
--    order, without duplicates). "NOTPROVIDED" is the ISO 20022 placeholder for "no id" and is never stored; an empty array means the
--    source carried no end-to-end id (neutral CSV has no such column). Existing rows get '{}' (their id was never captured).
--  * remittance_text: the parsers reject (BANK_REMITTANCE_TOO_LONG) instead of truncating; the stored limit is raised from 1000 to 100000
--    characters so that the combined unstructured remittance of all transaction details of a batch entry is kept whole.
-- The table keeps its tenant-scoped key, forced RLS policy and table-level grants from 0003/0007; new columns are covered by them.
ALTER TABLE app.bank_transactions
  ADD COLUMN end_to_end_ids text[] NOT NULL DEFAULT '{}'
    CONSTRAINT bank_tx_e2e_check CHECK (array_position(end_to_end_ids, NULL) IS NULL);

ALTER TABLE app.bank_transactions DROP CONSTRAINT bank_transactions_remittance_text_check;
ALTER TABLE app.bank_transactions ADD CONSTRAINT bank_transactions_remittance_text_check CHECK (length(remittance_text) <= 100000);
