# ERP posting buffer export (`invoiceos.posting-neutral/1`) and posting confirmation import (`POSTING_CONFIRMATION`)

**Source of truth:** `src/Infrastructure/Features/Automate/AutomateServices.cs`:
- `PostingService.ExportFormat = "invoiceos.posting-neutral/1"`;
- `PostingService.ExportAsync`, `DownloadExportAsync` and `ProcessConfirmationAsync`;
- `PostingEngine.ProposalHash`.

Also:
- `src/Infrastructure/Features/Guard/GuardServices.cs` (`MonthEndService.Csv`);
- `src/Domain/Common/Hashing.cs` (`StableKey`);
- `src/Domain/Rules/RuleEngine.cs` (`PostingLine`);
- `src/Api/Endpoints/AutomateEndpoints.cs`;
- `src/Infrastructure/Database/Migrations/0004_automate.sql` and `0009_workflow_additions.sql`.

The confirmation file has no format identifier or parser version constant.

InvoiceOS never writes to an ERP database. Approved posting proposals are handed over as a **buffer file**. The ERP,
or the person who loads the file into it, then returns a **confirmation file**. Only that file moves a proposal to
"posted". Posted status is never inferred.

---

## 1. Lifecycle

```
posting proposal:  NEEDS_REVIEW ─approve─► APPROVED / AUTO_APPROVED ─export─► EXPORTED ─confirmation─► POSTING_CONFIRMED
                                                                                         └────────────► POSTING_REJECTED
ERP export file:   GENERATED ─download─► DOWNLOADED ─confirmation (≥1 matching row)─► CONFIRMATION_IMPORTED
```

Posting proposals are only generated for documents with source `KSEF` or `MANUAL_XML`
(`PostingService.ApplyAsync`). Documents imported through the neutral ERP format never appear in this export.

---

## 2. Export file (what the ERP receives)

### 2.1 Generating and downloading

| Endpoint | Permission | Effect |
|---|---|---|
| `POST /api/o/{officeId}/c/{companyId}/postings/exports` | `DocumentsExport` **and** `PostingsApprove`; company writable | Generates one file with **every** eligible proposal of the company. No period filter is applied. Returns `ErpExportDto { id, format, objectId, proposalCount, contentSha256, status: "GENERATED", ... }`. |
| `GET .../postings/exports` | `DocumentsRead` | Lists the last 100 exports, with `contentSha256` and `status`. |
| `GET .../postings/exports/{id}/download` | `DocumentsExport` | Streams the stored bytes as `text/csv`, file name `dekrety-{exportId without hyphens}.csv`. Sets the status `GENERATED` → `DOWNLOADED`. It can be downloaded again at any time. |

**Eligible proposals** meet all of these conditions:

- `mode = 'ACTIVE'`;
- `status` is `APPROVED` or `AUTO_APPROVED`;
- `approval_hash = proposal_hash`, meaning the approval is bound to exactly this proposal content.

They are locked (`FOR UPDATE`) and ordered by document `issue_date` ascending, with null dates last (PostgreSQL
default), then by proposal id. If there are none, the request fails with `400 NOTHING_TO_EXPORT`.

After the file is stored, every exported proposal becomes `EXPORTED` with `export_id` set. A proposal is therefore
exported only once.

### 2.2 File format

| Property | Value |
|---|---|
| Encoding | UTF-8, **no BOM** (`Encoding.UTF8.GetBytes`) |
| Delimiter | `;` |
| Line terminator | `Environment.NewLine` of the API process (`StringBuilder.AppendLine`). This is LF on Linux and CRLF on Windows. |
| Header | always present, exactly as shown below |
| Rows | **one row per posting line.** A proposal with N lines produces N rows that share `proposal_id` and `proposal_hash`. |
| Integrity | The SHA-256 of the exact bytes is computed when the file is stored. It is kept as `erp_exports.content_sha256` (lower-case hex) and returned as `contentSha256`. A download re-verifies the stored object against this hash and fails if it does not match. |

```
format;export_id;proposal_id;proposal_hash;document_id;ksef_number;invoice_number;issue_date;line_no;account;side;amount;currency
```

| # | Column | Content |
|---|---|---|
| 1 | `format` | Always `invoiceos.posting-neutral/1` |
| 2 | `export_id` | UUID of this export: lower case, hyphenated, the same on every row |
| 3 | `proposal_id` | UUID of the posting proposal |
| 4 | `proposal_hash` | 64 lower-case hex characters (section 2.3) |
| 5 | `document_id` | UUID of the InvoiceOS document |
| 6 | `ksef_number` | KSeF number or empty. Passed through `MonthEndService.Csv` (see the escaping rules below). |
| 7 | `invoice_number` | Invoice number or empty. Passed through `MonthEndService.Csv`. |
| 8 | `issue_date` | `YYYY-MM-DD`, or empty if unknown |
| 9 | `line_no` | 1-based line number within the proposal |
| 10 | `account` | Chart-of-accounts code, written raw with no escaping. Approved chart codes match `^[0-9A-Za-z][0-9A-Za-z\-./]{0,39}$`, so they contain no `;`. |
| 11 | `side` | `Dr` (debit) or `Cr` (credit) |
| 12 | `amount` | `DecimalText.Format2`: invariant culture, `.` as the decimal separator, exactly 2 decimals, no thousands separators. The value is the document's net, VAT or gross amount, as selected by the rule. Lines with amount 0 are left out. The sign is not normalized. |
| 13 | `currency` | The document currency (3 letters), or empty |

**Escaping by `MonthEndService.Csv`** (columns 6 and 7 only):

1. A value that starts with `=`, `+`, `-`, `@`, TAB or CR gets a `'` prefix, to block spreadsheet formula injection.
   For example, an invoice number `-5` is exported as `'-5`.
2. The value is then wrapped in `"` with `""` escaping if it contains `;`, `"` or LF. **A CR that is not the first
   character does not trigger quoting.**

### 2.3 `proposal_hash`

`PostingEngine.ProposalHash` is defined as:

```
Hashing.StableKey(documentId "N", ruleSetId "N", outcome kind, rule key, reason code,
                  for each line: account + ":" + side + ":" + amount (invariant, full precision))
```

`StableKey` builds `length:value|` for each component (null is written as `␀`) and takes the SHA-256 of the UTF-8
text, as lower-case hex.

The ERP does not need to recompute the hash. It must **echo it back unchanged** in the confirmation. A proposal's hash
never changes. When rules are re-applied, a new proposal is created and the old one is superseded, but only while it
is still `NEEDS_REVIEW`.

### 2.4 Example rows (illustrative; ids and hashes are synthetic)

```csv
format;export_id;proposal_id;proposal_hash;document_id;ksef_number;invoice_number;issue_date;line_no;account;side;amount;currency
invoiceos.posting-neutral/1;0193f0a0-0000-7000-8000-000000000000;0193f0a0-0001-7000-8000-000000000001;5d2c0a7e4b9f1c3d8e6a2b4c6d8e0f1a3b5c7d9e1f2a4b6c8d0e2f4a6b8c0d2e;0193f0a0-0002-7000-8000-000000000001;;FZ/DEMO/2026/11/017;2026-11-05;1;402;Dr;100.00;PLN
invoiceos.posting-neutral/1;0193f0a0-0000-7000-8000-000000000000;0193f0a0-0001-7000-8000-000000000001;5d2c0a7e4b9f1c3d8e6a2b4c6d8e0f1a3b5c7d9e1f2a4b6c8d0e2f4a6b8c0d2e;0193f0a0-0002-7000-8000-000000000001;;FZ/DEMO/2026/11/017;2026-11-05;2;221;Dr;8.00;PLN
invoiceos.posting-neutral/1;0193f0a0-0000-7000-8000-000000000000;0193f0a0-0001-7000-8000-000000000001;5d2c0a7e4b9f1c3d8e6a2b4c6d8e0f1a3b5c7d9e1f2a4b6c8d0e2f4a6b8c0d2e;0193f0a0-0002-7000-8000-000000000001;;FZ/DEMO/2026/11/017;2026-11-05;3;202;Cr;108.00;PLN
```

---

## 3. Confirmation file (what the ERP returns)

### 3.1 Upload

`POST /api/o/{officeId}/c/{companyId}/imports` (multipart form) with `kind = POSTING_CONFIRMATION` and `file` = the
CSV (stored as `text/csv`).

- **Permission:** `PostingsApprove`. The company must be writable and the subscription must have the `Write`
  capability.
- **Processing:** the worker job is `import.posting_confirmation`. The whole file is loaded into memory and processed
  in **one database transaction**.

### 3.2 Syntax

| Property | Value |
|---|---|
| Encoding | `Encoding.UTF8` with BOM detection. The UTF-8 BOM is skipped, and UTF-16/32 BOMs are also detected. **Invalid bytes are replaced with U+FFFD, not rejected.** |
| Delimiter | `;` (fixed) |
| Quoting and line breaks | `CsvStreamReader`: see [erp-neutral-v1.md §3.2](erp-neutral-v1.md#32-csv-syntax-csvstreamreader) |
| Header | Trimmed and lower-cased, so matching is case-insensitive. **Required:** `proposal_id`, `proposal_hash`, `result`. **Optional:** `erp_reference`. Columns may be in any order, and other columns are ignored. |
| Blank lines | **Not skipped.** A blank line is counted and rejected with `PROPOSAL_ID_INVALID`. |

If the file is empty or a required column is missing, the import ends `FAILED` with `CONFIRMATION_HEADER_INVALID`.

```
proposal_id;proposal_hash;result;erp_reference
```

### 3.3 Columns

Every cell is trimmed first.

| Column | Rule |
|---|---|
| `proposal_id` | Must parse with .NET `Guid.TryParse`. The hyphenated form from the export works. Otherwise the row is rejected with `PROPOSAL_ID_INVALID`. |
| `proposal_hash` | Compared **exactly** with the stored hash (SQL `=`, so it is case-sensitive). Echo the lower-case value from the export. |
| `result` | Upper-cased, then it must be `POSTED` or `REJECTED`. Otherwise the row is rejected with `RESULT_INVALID`. |
| `erp_reference` | Optional, for example the ERP's journal or document number. **It is silently truncated to 200 characters.** An empty value is stored as `NULL`. |

### 3.4 Processing and hash binding

For each row, in file order:

1. If `proposal_id` is not a GUID, the row is rejected with `PROPOSAL_ID_INVALID`.
2. If `result` is not `POSTED` or `REJECTED`, the row is rejected with `RESULT_INVALID`.
3. Otherwise the row is applied with one conditional update:

   ```sql
   UPDATE app.posting_proposals
      SET status = 'POSTING_CONFIRMED' | 'POSTING_REJECTED', erp_reference = NULLIF(@ref,''),
          confirmed_at = now(), confirmation_import_id = @importId
    WHERE company_id = @companyId AND id = @proposal_id
      AND status = 'EXPORTED' AND proposal_hash = @proposal_hash
   RETURNING export_id
   ```

   If no proposal matches, the row is **refused** with **`PROPOSAL_NOT_EXPORTED_OR_HASH_MISMATCH`** (column
   `proposal_id`), and nothing changes. This covers all of these cases:

   - the hash differs from the exported hash, for example a stale or edited hash;
   - the proposal id is unknown or belongs to another company;
   - the proposal was never exported;
   - the proposal was **already confirmed or rejected**.

   `POSTED` sets `POSTING_CONFIRMED`; `REJECTED` sets `POSTING_REJECTED`.

After all rows, every export that had at least one proposal confirmed by this file is set to
`CONFIRMATION_IMPORTED`, with `confirmation_import_id` = this import. This happens even if only some of the export's
proposals were confirmed. A later confirmation import for the same export overwrites `confirmation_import_id`.

**One row per proposal.** The export has one row per *line*, but the confirmation needs one row per *proposal*. If a
proposal appears on several rows, the first valid row is applied. Later rows for the same proposal are refused with
`PROPOSAL_NOT_EXPORTED_OR_HASH_MISMATCH`, because the proposal is no longer `EXPORTED`.

### 3.5 Idempotency

- **First valid row wins.** The update only matches while a proposal is `EXPORTED`. Re-importing the same confirmation
  file changes nothing, and every row is refused with `PROPOSAL_NOT_EXPORTED_OR_HASH_MISMATCH`.
- **No correction by re-import.** A `REJECTED` cannot be turned into `POSTED`, or the other way round, by importing
  again.
- **Job replay:** a replay of a job that already ended (`COMPLETED`, `COMPLETED_WITH_REJECTIONS` or `FAILED`) does
  nothing.
- **Unexpected errors** roll back the whole file, so no row is applied.

### 3.6 Result

| Field | Value |
|---|---|
| `rows_read` | Data records read, including blank lines. It stops at the `TOO_MANY_ROWS` row. |
| `rows_accepted` | Rows applied |
| `rejections` | `{ "row": n, "code": "...", "column": "..." or null }`, at most 1000 entries. `row` is the 1-based data-record number, not counting the header. |
| `rows_rejected` | Number of stored rejection entries |
| `status` | `COMPLETED`, `COMPLETED_WITH_REJECTIONS`, or `FAILED` (`CONFIRMATION_HEADER_INVALID`, or a CSV-limit error) |

### 3.7 Example (synthetic; the ids and hash must be copied from the export)

```csv
proposal_id;proposal_hash;result;erp_reference
0193f0a0-0001-7000-8000-000000000001;5d2c0a7e4b9f1c3d8e6a2b4c6d8e0f1a3b5c7d9e1f2a4b6c8d0e2f4a6b8c0d2e;POSTED;PK/DEMO/2026/12/0001
0193f0a0-0001-7000-8000-000000000002;0000000000000000000000000000000000000000000000000000000000000000;POSTED;PK/DEMO/2026/12/0002
```

The first row is applied if it matches an exported proposal and its hash. The second row's hash does not match, so it
is refused with `PROPOSAL_NOT_EXPORTED_OR_HASH_MISMATCH`.

---

## 4. Limits

| Limit | Value | Where |
|---|---|---|
| Confirmation upload size | 1 byte to 200 MiB (`400 FILE_SIZE_INVALID`) | `ImportService.MaxUploadBytes` |
| Request body / multipart | 206 MiB per request (HTTP 413 above it); multipart 210 MiB; 64 form values | `ConnectEndpoints`, `src/Api/Program.cs` |
| Upload rate | 30 per minute per user (`429`) | `upload` rate-limit policy |
| Confirmation rows | 200,000 data rows. Row 200,001 is rejected with `TOO_MANY_ROWS` and processing stops; earlier rows remain applied. | `ProcessConfirmationAsync` |
| Field length | 4096 characters (`CSV_FIELD_TOO_LONG`) | `CsvLimits` |
| Fields per record | nominal 200. 201 are accepted in practice and 202 are rejected (`CSV_TOO_MANY_COLUMNS`). | `CsvLimits`, `CsvStreamReader` |
| Records | 2,000,000 including the header (`CSV_TOO_MANY_ROWS`) | `CsvLimits` |
| `erp_reference` | 200 characters (silently truncated) | `ProcessConfirmationAsync`; the column check is in `0009_workflow_additions.sql` |
| Stored rejection entries | 1000 | `ProcessConfirmationAsync` |
| Export size | No explicit cap. All eligible proposals go into one file, built in memory. | `ExportAsync` |

---

## 5. Behaviour not specified, or worth knowing

- The export's `amount` is rounded to 2 decimals (`Format2`), but the proposal hash uses the full-precision amount. If
  a source amount had more than 2 decimals, the file would show a rounded value.
- The line terminator depends on the server OS, unlike `SafeCsvWriter`, which always writes CRLF.
- The confirmation does not check the `format` or `export_id` columns, even if they are present. It is not tied to a
  specific export: a proposal from any export of the company can be confirmed.
- Whether the ERP must confirm every proposal of an export is not enforced. An export is marked
  `CONFIRMATION_IMPORTED` after one matching row.
