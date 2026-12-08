# ERP posting buffer export (`invoiceos.posting-neutral/1`) and posting confirmation import (`POSTING_CONFIRMATION`)

**Source of truth:** `src/Infrastructure/Features/Automate/AutomateServices.cs`:
- `PostingService.ExportFormat = "invoiceos.posting-neutral/1"`;
- `PostingService.ExportAsync`, `DownloadExportAsync` and `ProcessConfirmationAsync`, with
  `MaxConfirmationRows = 200_000`;
- `PostingEngine.ProposalHash`.

Also:
- `src/Infrastructure/Features/Platform/PlatformServices.cs` (`Csv.Cell`, used through `MonthEndService.Csv` in
  `src/Infrastructure/Features/Guard/GuardServices.cs`);
- `src/Domain/Imports/StrictUtf8.cs` and `src/Domain/Imports/CsvStreamReader.cs`;
- `src/Domain/Common/Hashing.cs` (`StableKey`);
- `src/Domain/Rules/RuleEngine.cs` (`PostingLine`);
- `src/Api/Endpoints/AutomateEndpoints.cs`;
- `src/Infrastructure/Database/Migrations/0004_automate.sql`, `0009_workflow_additions.sql` and
  `0014_export_confirmation_states.sql`.

The confirmation file has no format identifier or parser version constant.

InvoiceOS never writes to an ERP database. Approved posting proposals are handed over as a **buffer file**. The ERP,
or the person who loads the file into it, then returns a **confirmation file**. Only that file moves a proposal to
"posted". Posted status is never inferred.

---

## 1. Lifecycle

```
posting proposal:  NEEDS_REVIEW ─approve─► APPROVED / AUTO_APPROVED ─export─► EXPORTED ─confirmation─► POSTING_CONFIRMED
                                                                                         └────────────► POSTING_REJECTED

ERP export file:   GENERATED ─download─► DOWNLOADED
                   GENERATED or DOWNLOADED ─confirmation─► PARTIALLY_CONFIRMED   (some proposals still EXPORTED)
                                                       └─► CONFIRMATION_IMPORTED (no proposal still EXPORTED)
                   PARTIALLY_CONFIRMED ─later confirmation─► PARTIALLY_CONFIRMED or CONFIRMATION_IMPORTED
```

- Downloading only changes `GENERATED` to `DOWNLOADED`. Downloading a confirmed or partly confirmed export does not
  change its status.
- A confirmation can be imported for an export that was never downloaded.
- Migration `0014_export_confirmation_states.sql` added `PARTIALLY_CONFIRMED` to the `erp_exports.status` check. It
  also changed every existing `CONFIRMATION_IMPORTED` export that still had an `EXPORTED` proposal to
  `PARTIALLY_CONFIRMED`.

Posting proposals are only generated for documents with source `KSEF` or `MANUAL_XML`
(`PostingService.ApplyAsync`). Documents imported through the neutral ERP format never appear in this export.

---

## 2. Export file (what the ERP receives)

### 2.1 Generating and downloading

| Endpoint | Permission | Effect |
|---|---|---|
| `POST /api/o/{officeId}/c/{companyId}/postings/exports` | `DocumentsExport` **and** `PostingsApprove`; company writable | Generates one file with **every** eligible proposal of the company. No period filter is applied. Returns `ErpExportDto { id, format, objectId, proposalCount, contentSha256, status: "GENERATED", ... }`. |
| `GET .../postings/exports` | `DocumentsRead` | Lists the last 100 exports, with `contentSha256` and `status` (`GENERATED`, `DOWNLOADED`, `PARTIALLY_CONFIRMED` or `CONFIRMATION_IMPORTED`). |
| `GET .../postings/exports/{id}/download` | `DocumentsExport` | Streams the stored bytes as `text/csv`, file name `dekrety-{exportId without hyphens}.csv`. Sets the status `GENERATED` → `DOWNLOADED`; other statuses are left unchanged. It can be downloaded again at any time. |

**Eligible proposals** meet all of these conditions:

- `mode = 'ACTIVE'`;
- `status` is `APPROVED` or `AUTO_APPROVED`;
- `approval_hash = proposal_hash`, meaning the approval is bound to exactly this proposal content.

They are locked (`FOR UPDATE`) and ordered by document `issue_date` ascending, with null dates last (PostgreSQL
default), then by proposal id. If there are none, the request fails with `400 NOTHING_TO_EXPORT`.

**Amount scale check.** While the file is built, every line amount must be exact at 2 decimal places
(`decimal.Round(amount, 2) == amount`). If any amount has a non-zero digit after the second decimal place, the
whole request fails with `400 EXPORT_AMOUNT_SCALE`. Nothing is stored and no proposal changes status. Amounts are
never rounded for the file.

After the file is stored, every exported proposal becomes `EXPORTED` with `export_id` set. A proposal is therefore
exported only once.

### 2.2 File format

| Property | Value |
|---|---|
| Encoding | UTF-8, **no BOM** (`Encoding.UTF8.GetBytes`) |
| Delimiter | `;` |
| Line terminator | **CRLF** (`\r\n`) after every line, the last line included, whatever the server OS |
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
| 6 | `ksef_number` | KSeF number or empty. Passed through `Csv.Cell` (see the escaping rules below). |
| 7 | `invoice_number` | Invoice number or empty. Passed through `Csv.Cell`. |
| 8 | `issue_date` | `YYYY-MM-DD`, or empty if unknown |
| 9 | `line_no` | 1-based line number within the proposal |
| 10 | `account` | Chart-of-accounts code, written raw with no escaping. Approved chart codes match `^[0-9A-Za-z][0-9A-Za-z\-./]{0,39}$`, so they contain no `;`. |
| 11 | `side` | `Dr` (debit) or `Cr` (credit) |
| 12 | `amount` | `DecimalText.Format2`: invariant culture, `.` as the decimal separator, exactly 2 decimals, no thousands separators. Because of the scale check in section 2.1, this is the exact amount, not a rounded one. The value is the document's net, VAT or gross amount, as selected by the rule. Lines with amount 0 are left out. The sign is not normalized. |
| 13 | `currency` | The document currency (3 letters), or empty |

**Escaping by `Csv.Cell`** (columns 6 and 7 only):

1. A value that starts with `=`, `+`, `-`, `@`, TAB or CR gets a `'` prefix, to block spreadsheet formula injection.
   For example, an invoice number `-5` is exported as `'-5`.
2. The value is then wrapped in `"` with `""` escaping if it contains `;`, `"`, LF or CR.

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

Each line below ends with CRLF in the actual file.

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
  in **one database transaction**, in two phases (section 3.4).

### 3.2 Syntax

| Property | Value |
|---|---|
| Encoding | **Strict UTF-8** (`StrictUtf8`). A leading UTF-8 BOM is skipped. Any invalid UTF-8 byte sequence fails the import (`FAILED`, `CSV_ENCODING_INVALID`) before any proposal is changed; bytes are never replaced with U+FFFD. A UTF-16 or UTF-32 file that starts with a BOM fails the same way. |
| Delimiter | `;` (fixed) |
| Quoting and line breaks | `CsvStreamReader`: see [erp-neutral-v1.md §3.2](erp-neutral-v1.md#32-csv-syntax-csvstreamreader) |
| Header | The first non-blank record. Trimmed and lower-cased, so matching is case-insensitive. **Required:** `proposal_id`, `proposal_hash`, `result`. **Optional:** `erp_reference`. Columns may be in any order, and other columns are ignored. |
| Blank lines | **Skipped**, before the header and between data rows. A record is blank when every field is empty or whitespace. Blank records are not counted in `rows_read` or toward the row limit, but they do count in row numbers (section 3.6). |

If the file is empty, contains only blank records, or a required column is missing, the import ends `FAILED` with
`CONFIRMATION_HEADER_INVALID`.

```
proposal_id;proposal_hash;result;erp_reference
```

### 3.3 Columns

Every cell is trimmed first. Cells missing at the end of a short row are read as empty strings.

| Column | Rule |
|---|---|
| `proposal_id` | Must parse with .NET `Guid.TryParse`. The hyphenated form from the export works. Otherwise the row is rejected with `PROPOSAL_ID_INVALID`. |
| `proposal_hash` | Compared **exactly** with the stored hash (SQL `=`, so it is case-sensitive). Echo the lower-case value from the export. |
| `result` | Upper-cased, then it must be `POSTED` or `REJECTED`. Otherwise the row is rejected with `RESULT_INVALID`. |
| `erp_reference` | Optional, for example the ERP's journal or document number. At most **200 characters** after trimming. A longer value rejects the row with `ERP_REFERENCE_TOO_LONG`; it is never truncated. An empty value is stored as `NULL`. |

### 3.4 Processing and hash binding

**Phase 1: read and check the whole file.** No proposal is touched in this phase.

- A file-level defect fails the import (`FAILED`, with `error_code` set) and nothing is applied. The row counters
  are not set (the API returns them as `null`) and `rejections` is empty. The defects are:
  - invalid UTF-8 (`CSV_ENCODING_INVALID`);
  - a CSV syntax or limit error (`CSV_FIELD_TOO_LONG`, `CSV_TOO_MANY_COLUMNS`, `CSV_TOO_MANY_ROWS`,
    `CSV_UNTERMINATED_QUOTE`);
  - a missing header or required column (`CONFIRMATION_HEADER_INVALID`);
  - more than 200,000 non-blank data rows (`TOO_MANY_ROWS`).
- Each non-blank data row is checked in this order, and the first failure rejects the row:
  1. `proposal_id` is not a GUID: `PROPOSAL_ID_INVALID`;
  2. `result` is not `POSTED` or `REJECTED`: `RESULT_INVALID`;
  3. `erp_reference` is longer than 200 characters: `ERP_REFERENCE_TOO_LONG`;
  4. the same `proposal_id` already appeared on an earlier row that passed checks 1–3: `DUPLICATE_PROPOSAL`
     (column `proposal_id`).

  The hash is not checked in this phase. So if the first row for a proposal has a wrong hash and a later row has
  the right one, the first row is used and refused in phase 2, and the later row is rejected as `DUPLICATE_PROPOSAL`.

**Phase 2: apply.** Each row that passed phase 1 is applied in file order with one conditional update:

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
- the proposal was **already confirmed or rejected**, for example by an earlier confirmation file.

`POSTED` sets `POSTING_CONFIRMED`; `REJECTED` sets `POSTING_REJECTED`.

Row rejections do not stop the other rows: every valid, matching row is applied even if other rows are rejected.
Only the file-level defects listed under phase 1 stop the whole file.

**Export status.** After all rows, every export that had at least one proposal updated by this file gets
`confirmation_import_id` = this import, and its status is recomputed:

- `PARTIALLY_CONFIRMED` if any proposal of that export is still `EXPORTED`;
- `CONFIRMATION_IMPORTED` if none is, meaning every proposal has an ERP outcome (posted or rejected).

A later confirmation import for the same export overwrites `confirmation_import_id` and recomputes the status, so a
`PARTIALLY_CONFIRMED` export becomes `CONFIRMATION_IMPORTED` once its last proposal is confirmed or rejected.

**One row per proposal.** The export has one row per *line*, but the confirmation needs one row per *proposal*.
Repeated rows for a proposal are rejected with `DUPLICATE_PROPOSAL`, as described above.

### 3.5 Idempotency

- **First outcome wins.** The update only matches while a proposal is `EXPORTED`. Re-importing the same confirmation
  file changes nothing, and every row is refused with `PROPOSAL_NOT_EXPORTED_OR_HASH_MISMATCH`.
- **No correction by re-import.** A `REJECTED` cannot be turned into `POSTED`, or the other way round, by importing
  again.
- **Job replay:** a replay of a job that already ended (`COMPLETED`, `COMPLETED_WITH_REJECTIONS` or `FAILED`) does
  nothing.
- **Unexpected errors** roll back the whole file, so no row is applied.

### 3.6 Result

| Field | Value |
|---|---|
| `rows_read` | Non-blank data records read, not counting the header. Rejected rows are included. |
| `rows_accepted` | Rows applied |
| `rows_rejected` | The total number of rejected rows, including any beyond the 1000 that are stored. <!-- depends on import-integrity fix --> |
| `rejections` | `{ "row": n, "code": "...", "column": "..." or null }`. At most 1000 entries are stored. <!-- depends on import-integrity fix --> Phase 1 rejections come first, in file order, then phase 2 rejections (`PROPOSAL_NOT_EXPORTED_OR_HASH_MISMATCH`), in file order. |
| `status` | `COMPLETED` if there are no rejections, `COMPLETED_WITH_REJECTIONS` if there are any, `FAILED` for a file-level defect (section 3.4) |

**Row numbers.** `row` counts CSV records with the header as row 1. Skipped blank records after the header are
counted, so `row` matches the record's position in the file. Blank records before the header are not counted. A
quoted field that contains a line break is still one record.

### 3.7 Example (synthetic; the ids and hash must be copied from the export)

```csv
proposal_id;proposal_hash;result;erp_reference
0193f0a0-0001-7000-8000-000000000001;5d2c0a7e4b9f1c3d8e6a2b4c6d8e0f1a3b5c7d9e1f2a4b6c8d0e2f4a6b8c0d2e;POSTED;PK/DEMO/2026/12/0001
0193f0a0-0001-7000-8000-000000000001;5d2c0a7e4b9f1c3d8e6a2b4c6d8e0f1a3b5c7d9e1f2a4b6c8d0e2f4a6b8c0d2e;POSTED;PK/DEMO/2026/12/0001
0193f0a0-0001-7000-8000-000000000002;0000000000000000000000000000000000000000000000000000000000000000;POSTED;PK/DEMO/2026/12/0002
```

- Row 2 is applied if it matches an exported proposal and its hash.
- Row 3 repeats the same proposal and is rejected with `DUPLICATE_PROPOSAL`.
- Row 4's hash does not match, so it is refused with `PROPOSAL_NOT_EXPORTED_OR_HASH_MISMATCH`.

If row 2 is applied and the export contained only these two proposals, the export becomes `PARTIALLY_CONFIRMED`,
because the second proposal is still `EXPORTED`.

---

## 4. Limits

| Limit | Value | Where |
|---|---|---|
| Confirmation upload size | 1 byte to 200 MiB (`400 FILE_SIZE_INVALID`) | `ImportService.MaxUploadBytes` |
| Request body / multipart | 206 MiB per request (HTTP 413 above it); multipart 210 MiB; 64 form values | `ConnectEndpoints`, `src/Api/Program.cs` |
| Upload rate | 30 per minute per user (`429`) | `upload` rate-limit policy |
| Confirmation rows | 200,000 non-blank data rows. More fail the whole import with `TOO_MANY_ROWS`, and nothing is applied. | `PostingService.MaxConfirmationRows` |
| Field length | 4096 characters (`CSV_FIELD_TOO_LONG`) | `CsvLimits` |
| Fields per record | 200 (`CSV_TOO_MANY_COLUMNS`) | `CsvLimits`, `CsvStreamReader` |
| Records | 2,000,000 including the header and blank records (`CSV_TOO_MANY_ROWS`) | `CsvLimits` |
| `erp_reference` | 200 characters (`ERP_REFERENCE_TOO_LONG`) | `ProcessConfirmationAsync`; the column check is in `0009_workflow_additions.sql` |
| Stored rejection entries | 1000; `rows_rejected` still counts all of them <!-- depends on import-integrity fix --> | `ProcessConfirmationAsync`, `DocumentImportProcessor.FinishAsync` |
| Export amount scale | 2 decimal places (`400 EXPORT_AMOUNT_SCALE`) | `ExportAsync` |
| Export size | No explicit cap. All eligible proposals go into one file, built in memory. | `ExportAsync` |

---

## 5. Behaviour not specified, or worth knowing

- The proposal hash uses the full-precision amount, while the file shows 2 decimals. Because of the scale check,
  the two can differ only in trailing zeros (for example `100.000` in the hash input and `100.00` in the file).
- The confirmation does not check the `format` or `export_id` columns, even if they are present. It is not tied to a
  specific export: one file can confirm proposals from several exports of the company, and each affected export's
  status is recomputed.
- A UTF-16 file **without** a BOM is not detected as an encoding error. Its NUL bytes are valid UTF-8, so it decodes
  to text that does not match the header names and fails with `CONFIRMATION_HEADER_INVALID`.
