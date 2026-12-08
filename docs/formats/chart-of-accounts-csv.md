# Chart of accounts CSV (`konto;nazwa[;aktywne]`)

**Source of truth:** `src/Infrastructure/Features/Automate/AutomateServices.cs`:
- `ChartService.ParseCsv`, `CreateDraftAsync`, `Validate`, `Hash`, `RequestApprovalAsync` and `ApplyApprovedAsync`,
  with `MaxAccounts = 5000`;
- `ApprovalService` and `ApprovalWorkflow`.

Also:
- `src/Api/Endpoints/AutomateEndpoints.cs` (`POST /charts/csv`);
- `src/Domain/Imports/CsvStreamReader.cs`;
- `src/Infrastructure/Database/Migrations/0004_automate.sql` (`chart_versions`, `chart_accounts`).

The format has no format identifier or parser version constant.

> **Known defect.** A CSV upload that passes all validation is currently **refused by the database**:
> - The endpoint creates the draft with `source = "CSV"` (`AutomateEndpoints.cs`, line 31).
> - The `chart_versions.source` column only allows `'MANUAL'` and `'IMPORT_CSV'` (`0004_automate.sql`, line 11).
>
> The insert therefore fails with a check-constraint violation. The API maps this to `400 VALUE_INVALID`, and no
> draft is created. The rest of this document describes the parser and workflow as written. Charts can still be
> created through the JSON endpoint `POST .../charts`, which uses source `MANUAL`.

---

## 1. Upload

`POST /api/o/{officeId}/c/{companyId}/charts/csv` (multipart form, one field `file`)

- The CSV is parsed **synchronously in the API request**. There is no import job.
- **Permission:** `RulesEdit` on the company, and the company must be writable (no kill switch).
- **Response:** `{ "id": "<chart version id>" }`. Errors are returned as HTTP problem details.
- **File size:**
  - the endpoint rejects an empty file or one larger than 5 MiB with `400 FILE_SIZE_INVALID` ("maks. 5 MB");
  - **however, this endpoint sets no per-endpoint request-size limit**, so Kestrel's global limit of **2 MiB** for the
    request body (`src/Api/Program.cs`, `MaxRequestBodySize`) applies first. The multipart body, including the file,
    must stay under 2 MiB.

---

## 2. Syntax

| Property | Value |
|---|---|
| Encoding | `StreamReader` with `Encoding.UTF8` and BOM detection. The UTF-8 BOM is skipped, and UTF-16/32 BOMs are also detected. **Invalid bytes are replaced with U+FFFD, not rejected.** |
| Delimiter | `;` (fixed) |
| Quoting and line breaks | `CsvStreamReader`: see [erp-neutral-v1.md §3.2](erp-neutral-v1.md#32-csv-syntax-csvstreamreader) |
| Blank lines | **Not skipped** (section 4) |

A CSV syntax or limit error is returned as `400`. The codes are `CSV_FIELD_TOO_LONG`, `CSV_TOO_MANY_COLUMNS`,
`CSV_TOO_MANY_ROWS` and `CSV_UNTERMINATED_QUOTE`.

---

## 3. Header and columns

The first record is the header. Header names are trimmed and matched **case-insensitively**, and each logical column
accepts a Polish or an English name:

| Logical column | Accepted header names | Required | Value rule |
|---|---|---|---|
| account code | `konto` or `code` | yes | trimmed |
| account name | `nazwa` or `name` | yes | trimmed |
| active flag | `aktywne` or `active` | no | see below |

- Column order is free. For each column, the first matching header cell is used. Other columns are ignored.
- If the file is empty, the request fails with `400 CSV_EMPTY`.
- If the code or name column is missing, it fails with `400 CSV_HEADER` ("Wymagane kolumny: konto;nazwa[;aktywne].").

### Active flag (`aktywne`)

The account is **active** (`true`) when any of these holds:

- the `aktywne` column is absent;
- the row has no cell at that position;
- the trimmed cell is exactly one of `""` (empty), `1`, `true`, `tak` or `TAK`.

**Every other value makes the account inactive (`false`).** Values such as `0`, `false`, `nie` and `N` are inactive.
So are values that look like "yes" but are not in the list, such as `True`, `TRUE`, `Tak` and `yes`. The matching is
case-sensitive except for the two spellings `tak` and `TAK`, and unknown values are not rejected.

---

## 4. Row handling

Every record after the header becomes one account entry, **including blank lines**:

- **Missing name cell:** if the row has no cell at the name position, the name is `""`. That then fails validation
  with `ACCOUNT_NAME_INVALID`.
- **Missing code cell:** the code cell is read **without a bounds check**. If the code column is not the first column
  and a row is shorter than the header (for example a blank line, including a blank line at the end of the file),
  parsing throws `ArgumentOutOfRangeException`. The API returns `500 INTERNAL`.
- **Blank line, code column first:** if the code column is first, a blank line becomes an account with an empty code.
  Validation then rejects the whole file with `CHART_INVALID` (`ACCOUNT_CODE_INVALID`, `ACCOUNT_NAME_INVALID`).
- **Too many rows:** reading a 5001st data record fails immediately with `400 CHART_TOO_LARGE`.

---

## 5. Validation (all or nothing)

`CreateDraftAsync` validates the whole list. If there is **any** issue, nothing is stored and the response is
`400 CHART_INVALID`, with one entry per issue. The entry's path is the account code.

| Issue code | Rule |
|---|---|
| `CHART_EMPTY` | The file has no accounts. |
| `CHART_TOO_LARGE` | More than 5000 accounts. |
| `ACCOUNT_CODE_INVALID` | The code must match `^[0-9A-Za-z][0-9A-Za-z\-./]{0,39}$`: 1–40 characters, ASCII letters and digits, plus `-`, `.` and `/` after the first character. The database enforces the same pattern. |
| `ACCOUNT_NAME_INVALID` | The name must be non-blank and at most 200 characters. |
| `ACCOUNT_DUPLICATE` | The code repeats an earlier code. Comparison is ordinal and case-sensitive, so `201` and `201` are duplicates but `abc` and `ABC` are not. |

Validation stops collecting issues once there are more than 100, so the response lists at most about 100 issues.

---

## 6. Versioning and approval (as implemented)

1. **Draft.** Each successful upload creates a **new** chart version:
   - `version` is the company's current maximum plus 1;
   - `status` is `DRAFT`;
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
202-01;Rozrachunki z dostawcami DEMO;nie
```

`ParseCsv` reads this as four accounts. `100`, `130` and `201` are active, and `202-01` is inactive. The file must
not end with an extra blank line (section 4). Because of the defect described at the top, uploading it currently
returns `400 VALUE_INVALID`.

---

## 8. Limits

| Limit | Value | Where |
|---|---|---|
| File size (code check) | 1 byte to 5 MiB (`400 FILE_SIZE_INVALID`) | `AutomateEndpoints` |
| Request body (effective) | 2 MiB (Kestrel global `MaxRequestBodySize`; no endpoint override). HTTP 413 above it. | `src/Api/Program.cs` |
| Multipart | 210 MiB `MultipartBodyLengthLimit`, 64 form values (the 2 MiB limit is reached first) | `src/Api/Program.cs` |
| Upload rate | 30 per minute per user (`429`) | `upload` rate-limit policy |
| Accounts | 5000 (`CHART_TOO_LARGE`) | `ChartService.MaxAccounts` |
| Account code | 1–40 characters, pattern above | `Validate`, plus a database check |
| Account name | 1–200 characters | `Validate`, plus a database check |
| Field length | 4096 characters (`CSV_FIELD_TOO_LONG`) | `CsvLimits` |
| Fields per record | nominal 200. 201 are accepted in practice and 202 are rejected (`CSV_TOO_MANY_COLUMNS`). | `CsvLimits`, `CsvStreamReader` |
| Reported issues | about 100 (collection stops after more than 100) | `Validate` |
