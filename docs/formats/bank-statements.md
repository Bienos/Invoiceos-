# Bank statement imports: neutral bank CSV and CAMT.053

**Source of truth:** `src/Domain/Bank/BankStatements.cs`:
- `BankNeutralCsvParser.FormatId = "invoiceos.bank-neutral/1"`;
- `Camt053Parser.SupportedNamespaces` = `camt.053.001.02` and `camt.053.001.08`.

Also: `src/Infrastructure/Features/Bank/BankServices.cs` (`BankImportProcessor`, `BankService.MaskAccount`),
`src/Infrastructure/Features/Connect/DocumentServices.cs` (`ImportService`), `src/Domain/Imports/CsvStreamReader.cs`,
`src/Domain/Common/Money.cs`, `src/Domain/Common/SafeXml.cs`, and
`src/Infrastructure/Database/Migrations/0003_guard.sql` and `0013_bank_end_to_end_ids.sql` (`bank_transactions`).

There is no parser version constant for bank imports. The statement format string is recorded instead (section 4).

InvoiceOS only reads statements. It never initiates payments.

---

## 1. Upload and dispatch

`POST /api/o/{officeId}/c/{companyId}/imports` (multipart form)

| `kind` | Parser | Stored content type |
|---|---|---|
| `BANK_CSV` | `BankNeutralCsvParser` | `text/csv` |
| `BANK_CAMT053` | `Camt053Parser` | `application/xml` |

- **Permission:** `BankImport` on the company. Both kinds also need write access (no kill switch) and the `Write`
  subscription capability.
- **Processing:** the worker job is `import.bank`. The parser is chosen **only by `kind`**: `BANK_CAMT053` uses the
  CAMT parser and every other bank kind uses the CSV parser. The file content and file name are not sniffed.
- **Memory:** the whole decrypted file is loaded into memory before parsing.
- **Manifest:** none. A `manifest` form field, if sent, is stored and ignored.

---

## 2. Neutral bank CSV (`BANK_CSV`, `invoiceos.bank-neutral/1`)

### 2.1 Encoding and syntax

| Property | Value |
|---|---|
| Encoding | Strict UTF-8 (`StrictUtf8TextReader`, the same reader as the ERP format, see [erp-neutral-v1.md §3.1](erp-neutral-v1.md#31-encoding)). One leading UTF-8 BOM is skipped. Invalid UTF-8, UTF-16/UTF-32 (with or without a BOM) and NUL characters fail with `CSV_ENCODING_INVALID`. |
| Delimiter | `;` (fixed: the worker calls the parser with its default) |
| Decimal separator | `,` (fixed) |
| Quoting and line breaks | the same `CsvStreamReader` rules as the ERP format: see [erp-neutral-v1.md §3.2](erp-neutral-v1.md#32-csv-syntax-csvstreamreader) |
| Blank lines | a record that is one empty field is skipped. It still advances the row counter (section 2.5). |

An encoding error is a file-level error: the import ends `FAILED` with `error_code` `CSV_ENCODING_INVALID` (once, no
retry) and nothing is stored.

### 2.2 Header

The first record is the header, and it must contain **all six** names below. Each header cell is trimmed and then
compared exactly and case-sensitively:

```
externalRef;bookingDate;amount;currency;counterpartyName;remittance
```

- Column order is free. Extra columns are ignored. If a name is repeated, the first occurrence is used.
- An empty file fails with `CSV_EMPTY`.
- Any missing name fails with `CSV_COLUMN_NOT_FOUND`. A file such as MT940, uploaded as `BANK_CSV`, ends here.

### 2.3 Columns

| Column | Rule | Stored as |
|---|---|---|
| `externalRef` | Trimmed. Must be non-empty, at most 200 characters, and unique among the accepted rows of the file (ordinal comparison). | `bank_transactions.bank_ref` |
| `bookingDate` | Trimmed. Exactly `YYYY-MM-DD` (invariant culture). | `booking_date` |
| `amount` | **Signed** amount with decimal comma. U+0020 spaces and U+00A0 no-break spaces are removed, so `1 230,00` is valid. Any `.` makes the amount invalid. Optional leading `+` or `-`. No exponent and no parentheses. At most 40 characters after the spaces are removed. At most 2 significant decimal places (`1,50` and `1,500` are accepted, `1,505` is not) and an absolute value of at most `9999999999999999.99`. | `amount`, `numeric(18,2)`, stored exactly |
| `currency` | Trimmed. Exactly 3 ASCII capital letters (`pln` is invalid). Only the shape is checked. | `currency` |
| `counterpartyName` | Raw cell, **not trimmed**. An empty cell is stored as an empty string. | `counterparty_name`, truncated to 200 characters |
| `remittance` | Raw cell, not trimmed (at most 4096 characters, the CSV field limit). | `remittance_text` |

The CSV has no columns for the counterparty account, end-to-end ID or reversal flag. Those are stored as
null, `{}` (no end-to-end ids) and `false`.

### 2.4 Sign convention

`amount` is stored exactly as signed in the file:

- **positive** means a credit (money received);
- **negative** means a debit (money paid out).

This is the convention of `BankTransaction.Amount` (`credit (+), debit (−)`). The CSV has no separate debit/credit
column. Zero is accepted.

### 2.5 Row checks and issue codes

Each data row is checked in this order. The first failure records one issue and skips the row.

| # | Check | Issue code |
|---|---|---|
| 1 | `externalRef` is empty or longer than 200 characters | `BANK_REF_INVALID` |
| 2 | `bookingDate` is not `YYYY-MM-DD` | `BANK_DATE_INVALID` |
| 3 | `amount` is not a valid amount | `BANK_AMOUNT_INVALID` |
| 4 | `amount` has a non-zero digit after the second decimal place | `BANK_AMOUNT_SCALE_EXCEEDED` |
| 5 | the absolute `amount` exceeds `9999999999999999.99` | `BANK_AMOUNT_OUT_OF_RANGE` |
| 6 | `currency` is invalid | `BANK_CURRENCY_INVALID` |
| 7 | `externalRef` repeats the reference of an earlier **accepted** row | `BANK_REF_INVALID` |

The issue path is `row N`. N counts **every** record after the header, including skipped blank lines, so a row after a
blank line has a higher N than its position among data rows.

For in-file duplicates, the duplicate check runs last and only accepted rows register their reference. A row rejected
by checks 1–6 does not reserve its reference: a later valid row with the same reference is accepted, and rows after an
accepted one with the same reference are reported as `BANK_REF_INVALID`.

### 2.6 Example (synthetic)

```csv
externalRef;bookingDate;amount;currency;counterpartyName;remittance
DEMO-TX-0001;2026-11-04;1 230,00;PLN;DEMO Nabywca Sp. z o.o.;FV/DEMO/2026/11/001
DEMO-TX-0002;2026-11-06;-108,00;PLN;DEMO Dostawca S.A.;"Zaplata; FZ/DEMO/2026/11/017"
```

This parses to two transactions with no issues:

- `+1230.00 PLN` on 2026-11-04;
- `-108.00 PLN` on 2026-11-06, with remittance `Zaplata; FZ/DEMO/2026/11/017`.

---

## 3. CAMT.053 (`BANK_CAMT053`)

### 3.1 Accepted documents

- **XML loading:** `SafeXml.Load` prohibits DTDs, uses no external resolver and accepts at most 100 Mi characters
  (104,857,600). A DTD, malformed XML or an oversized document fails with `XML_REJECTED`.
- **Namespace:** the root element's namespace must be exactly one of:
  - `urn:iso:std:iso:20022:tech:xsd:camt.053.001.02`
  - `urn:iso:std:iso:20022:tech:xsd:camt.053.001.08`

  Any other namespace or version (for example `camt.053.001.04`) fails with `BANK_FORMAT_UNSUPPORTED`. The root
  element's local name is not checked.
- **XSD:** the document is not validated against an XSD.
- **Character encoding:** only encodings available in .NET without extra providers work. UTF-8, UTF-16 and ISO-8859-1
  are accepted. A document that declares `ISO-8859-2` or `windows-1250` fails with `XML_REJECTED`; this was checked
  against the built assembly. No `CodePagesEncodingProvider` is registered in `src/`.

### 3.2 Elements read

Paths are relative to the root and are read in the document's namespace. Each child is taken from its *first*
matching element unless stated otherwise.

| Element | Use |
|---|---|
| `BkToCstmrStmt/Stmt` (all) | statements. Each `Stmt` is kept as its own statement (section 4). |
| `Stmt/Acct/Id/IBAN` | Account IBAN **of that statement** (blank or absent: no account). |
| `Stmt/Ntry` (all) | entries |
| `Ntry/Sts/Cd`, or the text of `Ntry/Sts` | status. Only `BOOK` is imported (see below). |
| `Ntry/Amt` | amount (see below) |
| `Ntry/Amt/@Ccy` | currency: trimmed, 3 ASCII capital letters |
| `Ntry/CdtDbtInd` | `CRDT` or `DBIT` |
| `Ntry/BookgDt/Dt` (trimmed), otherwise `Ntry/BookgDt/DtTm` | booking date (section 3.2 below) |
| `Ntry/AcctSvcrRef`, else `Ntry/NtryRef`, else `Refs/AcctSvcrRef` of the first `TxDtls` | bank reference (the first non-blank one, in that order) |
| `Ntry/NtryDtls/TxDtls` (**all**, of every `NtryDtls`) | transaction details of the entry |
| `TxDtls/RltdPties/Dbtr` (CRDT) or `.../Cdtr` (DBIT), then `Nm`, or `Pty/Nm` | counterparty name: kept only if every detail that names one names the same one; otherwise unknown (null) |
| `TxDtls/RltdPties/DbtrAcct/Id/IBAN` (CRDT) or `.../CdtrAcct/Id/IBAN` (DBIT) | counterparty account (IBAN only), with the same single-value rule |
| `TxDtls/RmtInf/Ustrd` (all, of all details) | remittance text: every non-empty `Ustrd`, in document order, joined with a single space |
| `Ntry/AddtlNtryInf` | remittance text when there is no `Ustrd` text |
| `TxDtls/Refs/EndToEndId` (all details) | end-to-end ids: trimmed, in document order, without duplicates. `NOTPROVIDED` (any case) and blank values are absent. Stored in `end_to_end_ids`. |
| `Ntry/RvslInd` | reversal flag: `true` or `1` gives `true` |

More detail on how entries are read:

- **One transaction per entry.** A batch-booked entry with several `TxDtls` stays **one** transaction with the booked
  `Ntry/Amt`. Per-detail amounts (`TxDtls/Amt`, `AmtDtls`) are not read and no amount is invented or split per
  detail; the remittance texts and end-to-end ids of all details are collected so that matching sees every reference.
- **Status:** entries whose status is not `BOOK` (for example `PDNG`, `INFO`) are skipped silently. They create no
  issue and are not counted as rows, but they do advance the entry number used in issue paths.
- **Amount:** parsed with the invariant culture: decimal point `.`, no spaces, no thousands separators, at most 40
  characters. It must be **non-negative**, have at most 2 significant decimal places and an absolute value of at most
  `9999999999999999.99`. The sign comes from `CdtDbtInd`: `CRDT` is stored as `+Amt` and `DBIT` as `−Amt`. `RvslInd`
  does not change the sign. It is stored as `is_reversal`.
- **Booking date:** `Dt` must be exactly `YYYY-MM-DD` after trimming. Otherwise `DtTm` (trimmed) must be a valid
  `xs:dateTime` with the date in its first 10 characters followed by `T`; the booking date is that date as written (the
  bank's local date). The time and time zone are not used to shift the date. Any other value, including a `DtTm`
  shorter than 11 characters, is `BANK_DATE_INVALID`; nothing throws.

### 3.3 Entry checks and issue codes

Booked entries are checked in this order. The first failure records an issue and skips the entry.

| # | Check | Issue code | Issue path |
|---|---|---|---|
| 1 | `Amt` is missing, invalid or negative | `BANK_AMOUNT_INVALID` | `/Stmt/Ntry[k]/Amt` |
| 2 | `Amt` has a non-zero digit after the second decimal place | `BANK_AMOUNT_SCALE_EXCEEDED` | `/Stmt/Ntry[k]/Amt` |
| 3 | `Amt` exceeds `9999999999999999.99` | `BANK_AMOUNT_OUT_OF_RANGE` | `/Stmt/Ntry[k]/Amt` |
| 4 | `@Ccy` is missing or invalid | `BANK_CURRENCY_INVALID` | `/Stmt/Ntry[k]/Amt/@Ccy` |
| 5 | `CdtDbtInd` is not `CRDT` or `DBIT` | `BANK_DIRECTION_INVALID` | `/Stmt/Ntry[k]/CdtDbtInd` |
| 6 | booking date is missing or invalid (section 3.2) | `BANK_DATE_INVALID` | `/Stmt/Ntry[k]/BookgDt` |
| 7 | the combined remittance text is longer than 100,000 characters | `BANK_REMITTANCE_TOO_LONG` | `/Stmt/Ntry[k]/NtryDtls` |
| 8 | the bank reference is longer than 200 characters | `BANK_REF_INVALID` | `/Stmt/Ntry[k]` |

`k` is the 1-based number of the `Ntry` across the whole file, counting every `Ntry` in every `Stmt`.

### 3.4 Surrogate reference

If none of the three reference elements has a non-blank value, the reference is derived from the entry's **content**,
never from its position in the file:

```
content    = StableKey("camt053-entry", statement IBAN, bookingDate "yyyy-MM-dd", Amt "0.00" (unsigned, invariant),
                       Ccy, CdtDbtInd, RvslInd "1"/"0", remittance text, end-to-end ids joined with LF,
                       counterparty name, counterparty account)
occurrence = 1 for the first entry in this file with this content, 2 for the second identical one, ...
reference  = "H2:" + first 32 hex characters of StableKey(content, occurrence)
```

`StableKey` is the SHA-256 (lower-case hex) of the length-prefixed components (`Hashing.StableKey`). The same entry
gets the same reference when it appears in another file or at another position (for example in an overlapping
statement), so re-imports deduplicate. Entries on different accounts differ through the IBAN. Two genuinely identical
entries on one account in one file get occurrence 1 and 2 and are both kept; an overlapping file that contains them
again in the same relative order deduplicates both.

The `H2:` prefix marks this version of the derivation. Surrogates written by earlier versions (`H:` prefix, which
included the entry position) do not deduplicate against `H2:` surrogates.

### 3.5 Not supported or ignored

The following are not read: `GrpHdr`, balances (`Bal`), `TxsSummry`, value date (`ValDt`), bank transaction codes
(`BkTxCd`), charges, per-detail amounts (`TxDtls/Amt`, `AmtDtls`), structured remittance (`RmtInf/Strd`), ultimate
debtor/creditor, and non-IBAN account identifiers (`Acct/Id/Othr`).

Not supported at all: MT940 and bank-specific dialects, camt.052/054, and other camt.053 versions. These fail closed
as described in section 3.1.

### 3.6 Example (synthetic, camt.053.001.08)

```xml
<?xml version="1.0" encoding="UTF-8"?>
<Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.08">
  <BkToCstmrStmt>
    <GrpHdr><MsgId>DEMO-MSG-1</MsgId><CreDtTm>2026-11-07T06:00:00+01:00</CreDtTm></GrpHdr>
    <Stmt>
      <Id>DEMO-STMT-1</Id>
      <Acct><Id><IBAN>PL00000000000000000000000000</IBAN></Id></Acct>
      <Ntry>
        <NtryRef>DEMO-N-1</NtryRef>
        <Amt Ccy="PLN">1230.00</Amt>
        <CdtDbtInd>CRDT</CdtDbtInd>
        <Sts><Cd>BOOK</Cd></Sts>
        <BookgDt><Dt>2026-11-04</Dt></BookgDt>
        <AcctSvcrRef>DEMO-BANK-REF-1</AcctSvcrRef>
        <NtryDtls>
          <TxDtls>
            <Refs><EndToEndId>DEMO-E2E-1</EndToEndId></Refs>
            <RltdPties>
              <Dbtr><Pty><Nm>DEMO Nabywca Sp. z o.o.</Nm></Pty></Dbtr>
              <DbtrAcct><Id><IBAN>PL11111111111111111111111111</IBAN></Id></DbtrAcct>
            </RltdPties>
            <RmtInf><Ustrd>FV/DEMO/2026/11/001</Ustrd></RmtInf>
          </TxDtls>
        </NtryDtls>
      </Ntry>
      <Ntry>
        <Amt Ccy="PLN">108.00</Amt>
        <CdtDbtInd>DBIT</CdtDbtInd>
        <Sts><Cd>BOOK</Cd></Sts>
        <BookgDt><DtTm>2026-11-06T10:15:00+01:00</DtTm></BookgDt>
        <AcctSvcrRef>DEMO-BANK-REF-2</AcctSvcrRef>
        <NtryDtls>
          <TxDtls>
            <RltdPties><Cdtr><Pty><Nm>DEMO Dostawca S.A.</Nm></Pty></Cdtr></RltdPties>
            <RmtInf><Ustrd>FZ/DEMO/2026/11/017</Ustrd></RmtInf>
          </TxDtls>
        </NtryDtls>
      </Ntry>
      <Ntry>
        <Amt Ccy="PLN">50.00</Amt>
        <CdtDbtInd>DBIT</CdtDbtInd>
        <Sts><Cd>PDNG</Cd></Sts>
        <BookgDt><Dt>2026-11-07</Dt></BookgDt>
      </Ntry>
    </Stmt>
  </BkToCstmrStmt>
</Document>
```

The format string is `camt.053.001.08` and there are no issues. Two transactions are produced; the pending third entry
is skipped:

- `DEMO-BANK-REF-1`: `+1230.00 PLN` on 2026-11-04. `AcctSvcrRef` takes priority over `NtryRef`.
- `DEMO-BANK-REF-2`: `-108.00 PLN` on 2026-11-06.

---

## 4. Import result (both kinds)

When the parser throws a domain error (`CSV_*`, `XML_REJECTED`, `BANK_FORMAT_UNSUPPORTED`), the import ends `FAILED`
with that `error_code` and nothing is stored. Otherwise:

1. **No valid transactions:** the import ends `FAILED`. The `error_code` is the first issue code, or
   `NO_BOOKED_ENTRIES` if there were no issues. This includes a CSV with a header but no rows.
2. **A source snapshot is created** with `source = 'BANK'`:

   | Field | Value |
   |---|---|
   | `period_from`, `period_to` | the earliest and latest booking date of the parsed transactions |
   | `record_count` | the number of parsed transactions |
   | `source_system` | the format string: `invoiceos.bank-neutral/1`, or the last segment of the CAMT namespace (for example `camt.053.001.08`) |

   Coverage is **never** `COMPLETE`:

   | Condition | `coverage_status` | `coverage_reason` |
   |---|---|---|
   | no issues | `UNKNOWN` | `SINGLE_ACCOUNT_STATEMENT_COMPLETENESS_NOT_DECLARED` |
   | any issue | `INCOMPLETE` | `ENTRIES_REJECTED` |

3. **One `bank_statements` row per statement**: one per CAMT `Stmt` (a statement without booked entries included),
   or one for the whole CSV file. Each row has:
   - the format string;
   - the masked account IBAN of that statement (CAMT only);
   - the SHA-256 of that upper-cased IBAN, stored as bytes;
   - `transaction_count` = the number of parsed transactions of that statement.
4. **Transactions** are inserted under their own statement with `ON CONFLICT (tenant_id, company_id, bank_ref,
   booking_date, amount, currency) DO NOTHING`. `bank_ref` and `remittance_text` are stored whole (the parsers reject
   longer values instead of truncating them); `end_to_end_ids` holds the end-to-end ids (`{}` when there are none).
   - **Deduplication key:** the transaction reference (`externalRef` for CSV; the bank reference for CAMT), booking
     date, signed amount (exact; the parsers reject amounts that `numeric(18,2)` would round) and currency, within
     the company. A transaction with that
     key already in the database, from this file or an earlier import, is skipped.
   - **Counterparty account:** stored masked only. Non-alphanumeric characters are removed and the result is
     upper-cased. If it has 8 characters or fewer, every character is replaced by `•`. Otherwise it is the first 2
     characters, then `•`, then the last 4.
5. **Payment matching** (`BankService.MatchAsync`) runs for the company in the same transaction. The text the
   matcher searches for references is the remittance text followed by the transaction's end-to-end ids, so a payment
   identified only by its end-to-end id (for example an invoice number set by the payer) can be matched.
6. **The import job is finished:**

   | Field | Value |
   |---|---|
   | `rows_read` | parsed transactions + issues |
   | `rows_accepted` | newly inserted transactions |
   | `rows_rejected` | **all** issues + skipped duplicates (not capped): `rows_read = rows_accepted + rows_rejected` |
   | `rejections` | up to 1000 issue entries `{ "row": null, "code": "...", "column": "<issue path>" }`, plus `{ "row": null, "code": "DUPLICATE_ENTRIES_SKIPPED", "column": null, "count": n }` if any duplicates were skipped |
   | `status` | `COMPLETED_WITH_REJECTIONS` if there is any entry, otherwise `COMPLETED` |

---

## 5. Limits

| Limit | Value | Where |
|---|---|---|
| Upload size | 1 byte to 200 MiB (`400 FILE_SIZE_INVALID`) | `ImportService.MaxUploadBytes` |
| Request body / multipart | 206 MiB per request (HTTP 413 above it); multipart 210 MiB; 64 form values | `ConnectEndpoints`, `src/Api/Program.cs` |
| Upload rate | 30 per minute per user (`429`) | `upload` rate-limit policy |
| CAMT document size | 100 Mi characters (`XML_REJECTED`) | `Camt053Parser.Parse` |
| CSV field length | 4096 characters (`CSV_FIELD_TOO_LONG`) | `CsvLimits` |
| CSV fields per record | 200; 201 are rejected (`CSV_TOO_MANY_COLUMNS`) | `CsvLimits`, `CsvStreamReader` |
| CSV records | 2,000,000 including the header and blank lines (`CSV_TOO_MANY_ROWS`) | `CsvLimits` |
| Amount text | 40 characters | `DecimalText.TryParseStrict` |
| Reference | 200 characters (`BANK_REF_INVALID`) | `BankTransactionLimits.MaxReference` |
| Remittance text | 100,000 characters (`BANK_REMITTANCE_TOO_LONG`; CSV cells are already limited to 4096) | `BankTransactionLimits.MaxRemittance`, `0013_bank_end_to_end_ids.sql` |
| Counterparty name | 200 characters stored (longer names are truncated in `counterparty_name`) | `BankImportProcessor.Clip` |
| Amount | at most 2 significant decimal places, absolute value at most `9999999999999999.99` (`BANK_AMOUNT_SCALE_EXCEEDED`, `BANK_AMOUNT_OUT_OF_RANGE`) | `StoredAmount` |
| Stored rejection entries | 1000 issues, plus one duplicate summary entry; `rows_rejected` counts all | `BankImportProcessor` |

---

## 6. Behaviour not specified, or worth knowing

- `PaymentMatcher` itself does not read `BankTransaction.EndToEndIds`; end-to-end ids reach it only through the
  composed match text (section 4, step 5).
- Counterparty names longer than 200 characters are truncated in `counterparty_name`.
- Structured remittance (`RmtInf/Strd`, for example creditor references) is not read.
- `bank.formats` in `GET /api/system/capabilities` is hard-coded to `LIVE` / available (see [README](README.md)).
