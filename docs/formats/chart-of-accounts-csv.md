# Chart of accounts CSV (`konto;nazwa[;aktywne]`)

**Source of truth:** `src/Infrastructure/Features/Automate/AutomateServices.cs`:
- `ChartService.ParseCsv`, `ParseActive`, `CreateDraftAsync`, `Validate`, `Hash`, `RequestApprovalAsync` and
  `ApplyApprovedAsync`, with `MaxAccounts = 5000` and `MaxCsvBytes = 5 * 1024 * 1024`;
- `ApprovalService` and `ApprovalWorkflow`.

Also:
- `src/Api/Endpoints/AutomateEndpoints.cs` (`POST /charts/csv`);
- `src/Domain/Imports/StrictUtf8.cs` and `src/Domain/Imports/CsvStreamReader.cs`;
- `src/Infrastructure/Database/Migrations/0004_automate.sql` (`chart_versions`, `chart_accounts`).

The format has no format identifier or parser version constant.

---

## 1. Upload

`POST /api/o/{officeId}/c/{companyId}/charts/csv` (multipart form, one field `file`)

- The CSV is parsed **synchronously in the API request**. There is no import job.
- **Permission:** `RulesEdit` on the company, and the company must be writable (no kill switch).
- **Response:** `{ "id": "<chart version id>" }`. Errors are returned as HTTP problem details.
- **Stored as:** a new chart version with `source = 'IMPORT_CSV'`. The JSON endpoint `POST .../charts` uses
  `source = 'MANUAL'`.
- **File size:** the file must be 1 byte to 5 MiB (5,242,880 bytes). Otherwise the request fails with
  `400 FILE_SIZE_INVALID` (the message says "maks. 5 MB").
- **Request size:** the endpoint sets its own request-size limit of 5 MiB + 64 KiB (5,308,416 bytes) for the whole
  request body, multipart framing included. A larger body is refused with HTTP 413. Kestrel's global 2 MiB limit does
  not apply to this endpoint.

---

## 2. Syntax

| Property | Value |
|---|---|
| Encoding | **Strict UTF-8** (`StrictUtf8`). A leading UTF-8 BOM is skipped. Any invalid UTF-8 byte sequence fails the request with `400 CSV_ENCODING_INVALID`; bytes are never replaced with U+FFFD. A UTF-16 or UTF-32 file that starts with a BOM is rejected the same way, because the BOM bytes are not valid UTF-8. UTF-16 text **without** a BOM is not detected as an encoding error: it decodes to text with NUL characters and then fails the header check (`CSV_HEADER`). |
| Delimiter | `;` (fixed) |
| Quoting and line breaks | `CsvStreamReader`: see [erp-neutral-v1.md §3.2](erp-neutral-v1.md#32-csv-syntax-csvstreamreader) |
| Blank lines | **Skipped**, before the header and between data rows. A record is blank when every field is empty or whitespace, so an empty line, a line of spaces and a line such as `;;` are all skipped. |

A CSV syntax or limit error fails the request with `400` and the reader's code: `CSV_FIELD_TOO_LONG`,
`CSV_TOO_MANY_COLUMNS`, `CSV_TOO_MANY_ROWS` or `CSV_UNTERMINATED_QUOTE`. The message starts with
"Plik CSV jest nieprawidłowy: ".

---

## 3. Header and columns

The first non-blank record is the header. Each header cell is trimmed and lower-cased (invariant culture), so matching
is case-insensitive. Each logical column accepts a Polish or an English name:

| Logical column | Accepted header names | Required | Value rule |
|---|---|---|---|
| account code | `konto` or `code` | yes | trimmed |
| account name | `nazwa` or `name` | yes | trimmed |
| active flag | `aktywne` or `active` | no | see below |

- Column order is free. For each logical column, the first header cell with either accepted name is used. Other
  columns, and cells beyond the header's width, are ignored.
- If the file is empty or contains only blank records, the request fails with `400 CSV_EMPTY`.
- If the code or name column is missing, it fails with `400 CSV_HEADER` ("Wymagane kolumny: konto;nazwa[;aktywne].").
- A file with a header and no data rows parses to zero accounts and is then rejected by validation with
  `CHART_EMPTY` (section 5).

### Active flag (`aktywne`)

The cell is trimmed and lower-cased, then matched against a fixed vocabulary:

| Meaning | Accepted values (any letter case) |
|---|---|
| active (`true`) | empty cell, `1`, `tak`, `true`, `yes` |
| inactive (`false`) | `0`, `nie`, `false`, `no` |

- **Any other value is rejected** with the row issue `ACTIVE_VALUE_INVALID` (section 4). For example `N`, `t`, `2`
  and `może` are rejected. Values are never guessed as inactive.
- The account is also **active** when the `aktywne` column is absent from the header, or when the row has no cell at
  that position (a row shorter than the header).

---

## 4. Row handling

Every non-blank record after the header is one account entry. Rows are checked in this order:

1. **Account limit.** If 5000 accounts have already been accepted, the request fails immediately with
   `400 CHART_TOO_LARGE`. Rows that were reported as issues do not count toward the 5000.
2. **Short row.** If the row has fewer cells than needed to reach both the code and the name column, it is reported
   as `ROW_TOO_SHORT`. For example, with the header `nazwa;konto` the row `Kasa` is too short.
3. **Active flag.** A value outside the vocabulary in section 3 is reported as `ACTIVE_VALUE_INVALID`.

A row that passes these checks becomes an account with the trimmed code, the trimmed name and the active flag. An
empty code or name is not a row issue: it is caught by validation (section 5).

**Row issues.** Parsing continues after a row issue, so every malformed row is reported. If there is at least one row
issue, the request fails with `400 CHART_INVALID` and lists the issues:

- each issue has the code (`ROW_TOO_SHORT` or `ACTIVE_VALUE_INVALID`), the path `wiersz N` and a Polish message;
- at most 100 row issues are listed;
- validation (section 5) does not run in that case, so account-level issues appear only once the row issues are fixed.

**Line numbers.** In `wiersz N`, the header is line 1 and every following record adds 1, **including skipped blank
records**. Blank records before the header are not counted. `N` counts CSV records, not physical lines, so a quoted
field that contains a line break does not increase it.

---

## 5. Validation (all or nothing)

`CreateDraftAsync` validates the whole list of accounts. If there is **any** issue, nothing is stored and the
response is `400 CHART_INVALID`, with one entry per issue. The entry's path is the account code.

| Issue code | Rule |
|---|---|
| `CHART_EMPTY` | The file has no accounts. |
| `CHART_TOO_LARGE` | More than 5000 accounts. (The parser normally stops at 5000 first, see section 4.) |
| `ACCOUNT_CODE_INVALID` | The code must match `^[0-9A-Za-z][0-9A-Za-z\-./]{0,39}$`: 1–40 characters, ASCII letters and digits, plus `-`, `.` and `/` after the first character. The database enforces the same pattern. |
| `ACCOUNT_NAME_INVALID` | The name must be non-blank and at most 200 characters. |
| `ACCOUNT_DUPLICATE` | The code repeats an earlier code. Comparison is ordinal and case-sensitive, so `201` and `201` are duplicates but `abc` and `ABC` are not. |

Validation stops collecting issues once there are more than 100, so the response lists at most about 100 issues.

---

## 6. Versioning and approval (as implemented)

1. **Draft.** Each successful upload creates a **new** chart version:
   - `version` is the company's current maximum plus 1;
   - `status` is `DRAFT`;
   - `source` is `IMPORT_CSV`;
   - `content_hash` is computed as shown below.

   ```
   content_hash = Hashing.StableKey( for each account, ordered by code (ordinal): code + "|" + name + "|" + ("1" | "0") )
   ```

   This is a lower-case hex SHA-256 over the length-prefixed components. There is no endpoint that edits a chart
   version: changing the chart means creating a new version.

2. **Request approval.** `POST .../charts/{id}/submit` with body `{ "reason": "..." }`:
   - requires `RulesEdit`, and the version must be `DRAFT` (otherwise `404 NOT_FOUND`);
   - creates a pending approval with subject `CHART` and subject hash = `content_hash`;
   - if an approval for the same version is already pending, the request fails with `409 APPROVAL_ALREADY_PENDING`.

3. **Decide.** `POST .../approvals/{approvalId}/decide` with body
   `{ "approve": true|false, "subjectHash": "<content_hash>", "reason": "..." }`:
   - requires `RulesApprove`;
   - the decider must not be the requester (`403 TWO_PERSON_RULE`);
   - `subjectHash` must equal the stored hash (`409 SUBJECT_CHANGED`);
   - the approval must still be pending (`409 APPROVAL_NOT_PENDING`).

   On **approve**:
   - the company's currently `APPROVED` chart version becomes `RETIRED`;
   - this version becomes `APPROVED`, with `approved_by` = the decider and `approved_at` = now;
   - the database also requires `approved_by <> created_by`, so the user who uploaded the draft cannot approve it;
   - only one `APPROVED` version per company is allowed (unique index `chart_one_approved`).

   On **reject**, the approval is `REJECTED` and the chart stays `DRAFT`.

Rule sets refer to a specific chart version (`rule_sets.chart_version_id`).

---

## 7. Example (synthetic)

```csv
konto;nazwa;aktywne
100;Kasa DEMO;tak
130;Rachunek bankowy DEMO;1

201;Rozrachunki z odbiorcami DEMO;
202-01;Rozrachunki z dostawcami DEMO;NIE
```

This creates a `DRAFT` chart version with four accounts. `100`, `130` and `201` are active (`201` has an empty cell),
and `202-01` is inactive. The blank line is skipped. If the last row were `202-01;Rozrachunki z dostawcami DEMO;N`,
the request would fail with `400 CHART_INVALID` and the issue `ACTIVE_VALUE_INVALID` at `wiersz 6`.

---

## 8. Limits

| Limit | Value | Where |
|---|---|---|
| File size | 1 byte to 5 MiB, 5,242,880 bytes (`400 FILE_SIZE_INVALID`) | `AutomateEndpoints`, `ChartService.MaxCsvBytes` |
| Request body | 5 MiB + 64 KiB, 5,308,416 bytes (endpoint `RequestSizeLimit`). HTTP 413 above it. | `AutomateEndpoints` |
| Multipart | 210 MiB `MultipartBodyLengthLimit`, 64 form values (the endpoint limit is reached first) | `src/Api/Program.cs` |
| Upload rate | 30 per minute per user (`429`) | `upload` rate-limit policy |
| Accounts | 5000 (`CHART_TOO_LARGE`) | `ChartService.MaxAccounts` |
| Account code | 1–40 characters, pattern above | `Validate`, plus a database check |
| Account name | 1–200 characters | `Validate`, plus a database check |
| Field length | 4096 characters (`CSV_FIELD_TOO_LONG`) | `CsvLimits` |
| Fields per record | 200 (`CSV_TOO_MANY_COLUMNS`) | `CsvLimits`, `CsvStreamReader` |
| Records | 2,000,000 including the header and blank records (`CSV_TOO_MANY_ROWS`) | `CsvLimits` |
| Listed row issues | 100 (`ROW_TOO_SHORT`, `ACTIVE_VALUE_INVALID`) | `ParseCsv` |
| Listed validation issues | about 100 (collection stops after more than 100) | `Validate` |
