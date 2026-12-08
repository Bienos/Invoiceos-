# Neutral ERP import format `invoiceos.erp-neutral/1`

**Source of truth:** `src/Domain/Imports/ErpImport.cs` (`ErpManifest.FormatId = "invoiceos.erp-neutral/1"`,
`ErpNeutralImporter.ParserVersion = "ERP-NEUTRAL-1.0"`), `src/Domain/Imports/CsvStreamReader.cs` (`CsvLimits`),
`src/Domain/Common/Money.cs` (`DecimalText`, `CurrencyCode`), `src/Domain/Common/FieldValue.cs` (`FieldValues`),
`src/Infrastructure/Features/Connect/DocumentServices.cs` (`ImportService`, `DocumentImportProcessor.ProcessErpAsync`),
`src/Infrastructure/Features/Connect/DocumentWriter.cs`, `src/Api/Endpoints/ConnectEndpoints.cs`.

This is InvoiceOS's own interchange format, not an ERP vendor format. An export is two files:

1. a **CSV file**, one invoice-level record per row, and
2. a **JSON manifest** that declares the period, direction, posting states, completeness, record count and SHA-256 of
   the CSV. It also maps the CSV header names to InvoiceOS's logical columns and can map source values.

Every row is checked against the manifest. Invalid values are rejected and counted, never guessed. Coverage is only
`COMPLETE` when the manifest declares a complete export and the hash, the record count and every row all check out.

---

## 1. Upload

`POST /api/o/{officeId}/c/{companyId}/imports` (multipart form)

| Form field | Value |
|---|---|
| `kind` | `ERP_NEUTRAL` |
| `file` | the CSV file (stored with content type `text/csv`) |
| `manifest` | the JSON manifest. Required for `ERP_NEUTRAL`: if it is missing, the request fails with `400 MANIFEST_REQUIRED`. |

- **Permission:** `DocumentsImport` on the company. The company must not be stopped by the kill switch, and the
  subscription must grant the `Write` capability.
- **Response:** `{ "id": "<import id>" }`. Parsing happens later in the worker (job kind `import.erp`).
- **Progress and results:** `GET /api/o/{officeId}/c/{companyId}/imports` and
  `GET /api/o/{officeId}/c/{companyId}/snapshots?source=ERP`.

Both files are stored encrypted as immutable originals before the job is queued. The CSV is stored as object kind
`ERP_FILE` and the manifest as `ERP_MANIFEST`.

---

## 2. Manifest (JSON)

### 2.1 Parsing rules

- The worker reads the stored manifest bytes with a strict UTF-8 decoder (`ErpManifest.Parse(byte[])`):
  - invalid UTF-8 bytes fail with `MANIFEST_INVALID` (they are not replaced);
  - one leading UTF-8 byte-order mark (`EF BB BF`) is accepted and ignored;
  - UTF-16 and UTF-32 manifests (with or without a BOM) are not valid UTF-8 JSON and fail with `MANIFEST_INVALID`.
- The JSON is deserialized with `System.Text.Json` defaults plus `MaxDepth = 8`, `RespectNullableAnnotations = true` and
  `AllowDuplicateProperties = false`. This means:
  - property names are **case-sensitive**. For example, `"Format"` is not `"format"`, so the manifest fails with
    `MANIFEST_UNSUPPORTED_FORMAT`.
  - unknown properties are ignored.
  - a property that appears twice in the same object fails with `MANIFEST_INVALID`.
  - comments and trailing commas are not allowed (`MANIFEST_INVALID`).
  - numbers must be JSON numbers. `"recordCount": "2"` and `"recordCount": 2.0` both fail with `MANIFEST_INVALID`.
  - dates must be `"YYYY-MM-DD"` strings. A date-time string for `periodFrom` fails with `MANIFEST_INVALID`.
- Any JSON syntax or type error gives `MANIFEST_INVALID`.
- The manifest is always validated completely (section 2.3) before the CSV is read. Every manifest error is a
  `MANIFEST_*` domain error: the import ends `FAILED` once with that code and the job is not retried.

### 2.2 Fields

| Field | JSON type | Default if omitted | Allowed values / rule | Error if violated |
|---|---|---|---|---|
| `format` | string | `""` | exactly `invoiceos.erp-neutral/1` | `MANIFEST_UNSUPPORTED_FORMAT` |
| `sourceSystem` | string | `""` | free text, at most 100 characters. Stored in the snapshot as given (never truncated). | `MANIFEST_INVALID` if longer than 100 characters or `null` |
| `exportedAt` | string (ISO 8601 date-time, parsed as `DateTimeOffset`) | null | Optional. Only checked as JSON. Not used by the import. | `MANIFEST_INVALID` if unparseable |
| `periodFrom` | string `YYYY-MM-DD` | **required** | First issue date covered by the export (inclusive). Stored as the snapshot period start. Rows are checked against it (section 3.6). | `MANIFEST_INVALID` if missing, `null` or unparseable |
| `periodTo` | string `YYYY-MM-DD` | **required** | Last issue date covered (inclusive). Must be on or after `periodFrom`. | `MANIFEST_INVALID` if missing, `null`, unparseable or before `periodFrom` |
| `direction` | string | `"both"` | `incoming`, `outgoing` or `both` (exact, lower case) | `MANIFEST_INVALID` |
| `postingStates` | array of strings | `[]` | Must be non-empty. Each element is `buffer` or `posted` (exact, lower case). Duplicates are not rejected. Rows are checked against it (section 3.6). | `MANIFEST_INVALID` |
| `completeness` | string | `"partial"` | `complete` or `partial` (exact, lower case) | `MANIFEST_INVALID` |
| `recordCount` | integer (64-bit) | `0` | No range check. Compared with the number of data rows read (section 5). | `MANIFEST_INVALID` if not an integer |
| `file` | object | object with the defaults below | Must not be `null`. | `MANIFEST_INVALID` |
| `file.sha256` | string | `""` | Exactly 64 hexadecimal characters (`0-9`, `a-f`, `A-F`). Compared case-insensitively with the computed lower-case hex SHA-256 of the CSV bytes. | `MANIFEST_INVALID` |
| `file.encoding` | string | `"utf-8"` | exactly `utf-8` (lower case; `UTF-8` is rejected) | `MANIFEST_INVALID` |
| `file.delimiter` | string | `";"` | `";"`, `","` or `"\t"` (tab) | `MANIFEST_INVALID` |
| `file.decimalSeparator` | string | `","` | `"."` or `","` | `MANIFEST_INVALID` |
| `columns` | object: logical name → CSV header name | `{}` | Must not be `null`. Must map every required logical column (section 3.3). Every key must be a known logical column. A mapped header name must not be `null`, empty or only whitespace. | `MANIFEST_INVALID`, `MANIFEST_MISSING_COLUMN`, `MANIFEST_UNKNOWN_COLUMN` |
| `valueMaps` | object: logical name → object (source value → target value) | `{}` | Must not be `null`; no map and no target value may be `null`. Keys are not validated. Only `postingState`, `direction` and `outOfKsefScope` are consulted (section 3.5). | `MANIFEST_INVALID` |

`file.delimiter` and `file.decimalSeparator` can both be `","`. The parser does not prevent it. In that case, an
amount that contains a comma must be quoted in the CSV.

### 2.3 Validation order

`ErpManifest.Validate()` runs the checks below in this order and stops at the first failure:

1. `format` (`MANIFEST_UNSUPPORTED_FORMAT`)
2. `sourceSystem` is not `null` and at most 100 characters (`MANIFEST_INVALID`)
3. `periodFrom` and `periodTo` are present (`MANIFEST_INVALID`)
4. `periodTo >= periodFrom` (`MANIFEST_INVALID`)
5. `direction` (`MANIFEST_INVALID`)
6. `completeness` (`MANIFEST_INVALID`)
7. `postingStates` (`MANIFEST_INVALID`)
8. `columns` is not `null` (`MANIFEST_INVALID`)
9. required columns (`MANIFEST_MISSING_COLUMN`)
10. per entry of `columns`, in manifest order: unknown key (`MANIFEST_UNKNOWN_COLUMN`), then empty header name (`MANIFEST_INVALID`)
11. `valueMaps` and its entries are not `null` (`MANIFEST_INVALID`)
12. `file` is not `null` (`MANIFEST_INVALID`)
13. `file.delimiter` (`MANIFEST_INVALID`)
14. `file.decimalSeparator` (`MANIFEST_INVALID`)
15. `file.encoding` (`MANIFEST_INVALID`)
16. `file.sha256` is 64 hex characters (`MANIFEST_INVALID`)

When the manifest is rejected, the import ends `FAILED` with that code as `error_code`, and no snapshot is created.
An `ERP_NEUTRAL` import row without a stored manifest fails with `MANIFEST_REQUIRED`.

### 2.4 JSON `null` values

`null` never reaches the importer:

| Field set to `null` | Result |
|---|---|
| `format` | `MANIFEST_UNSUPPORTED_FORMAT` |
| `sourceSystem`, `file`, `columns`, `valueMaps`, `postingStates`, `file.sha256`, `file.encoding`, `file.delimiter`, `file.decimalSeparator`, `direction`, `completeness` | `MANIFEST_INVALID` (rejected by the deserializer, because these members are non-nullable, or by the validator) |
| `periodFrom`, `periodTo` | `MANIFEST_INVALID` (required) |
| an element of `postingStates` | `MANIFEST_INVALID` |
| a value inside `columns` | `MANIFEST_INVALID` |
| a map, or a target value inside a map, in `valueMaps` | `MANIFEST_INVALID` |
| `exportedAt` | accepted (optional) |

---

## 3. CSV file

### 3.1 Encoding

- The bytes are decoded as strict UTF-8 (`StrictUtf8TextReader`: `UTF8Encoding(throwOnInvalidBytes: true)`, **no**
  byte-order-mark detection). Invalid UTF-8 anywhere in the file, including an incomplete multi-byte sequence at the
  very end, is a file-level error: `CSV_ENCODING_INVALID`.
- One leading UTF-8 BOM (`EF BB BF`) is accepted and skipped.
- UTF-16 and UTF-32 files are rejected with `CSV_ENCODING_INVALID`, with or without a BOM: their BOMs are invalid
  UTF-8, and a BOM-less UTF-16/UTF-32 file contains NUL characters.
- A NUL character (U+0000) anywhere in the file is rejected with `CSV_ENCODING_INVALID`.
- The SHA-256 is computed over **all raw bytes of the file**, including any BOM and any bytes after the last record.

### 3.2 CSV syntax (`CsvStreamReader`)

The delimiter is `file.delimiter`. The quote character is always `"`.

- **Quoting.** A field is quoted only if its first character is `"`.
  - Inside quotes, `""` stands for one `"`. The delimiter, CR and LF are literal.
  - Characters after the closing quote are appended to the field, up to the next delimiter or line end: `"ab"c` is
    read as `abc`. This is not an error.
  - A `"` that is not the first character of a field is literal. For example, ` "a;b"` with a leading space is split
    into ` "a` and `b"`.
- **Record ends.** Outside quotes, a record ends at LF, CRLF or a lone CR.
- **Last record.** The last record does not need a trailing line break. A final line break does not create an extra
  record.
- **End of file inside quotes.** This fails with `CSV_UNTERMINATED_QUOTE`.
- **Trimming.** The reader does not trim fields. Trimming is done per column (section 3.4).
- **Header.** The first record is the header. An empty file fails with `CSV_EMPTY`.
- **Blank records.** A record that is exactly one empty field (an empty line) is skipped. It does not count as a row
  and does not affect row numbers. A line such as `;;;` or `"  "` is **not** blank. It is processed and normally
  rejected with `MISSING_REQUIRED`.
- **Short and long rows.** Records with fewer fields than the header are allowed: missing cells are treated as empty.
  Extra fields are ignored. There is no check that the column count matches the header. Every record, including the
  header, may have at most 200 fields (section 8).

### 3.3 Header and logical columns

For each entry in `columns`, the parser searches the header for a cell whose **trimmed** text equals the mapped name.
The comparison is exact and case-sensitive. The mapped name itself is not trimmed. If a header name appears more than
once, the first occurrence is used.

- If a mapped header name is not found, the file fails with `CSV_COLUMN_NOT_FOUND`.
- Header columns that are not mapped are ignored.
- Two logical columns may map to the same CSV column.

| Logical column | Required in `columns` | Parsing (after trimming the cell) | Empty cell | Stored as |
|---|---|---|---|---|
| `externalId` | **yes** | Text, at most 200 characters, unique within the file | row rejected (`MISSING_REQUIRED`) | `documents.external_id`; row identity inside the snapshot |
| `invoiceNumber` | **yes** | Text | accepted as *missing* | `invoice_number` (column truncated to 256 characters) |
| `currency` | **yes** | Exactly 3 ASCII capital letters `A`–`Z`. Only the shape is checked, not the ISO 4217 list. | row rejected (`INVALID_CURRENCY`) | `currency` |
| `grossTotal` | **yes** | Amount (section 3.4) | accepted as *missing*, not zero | `gross_total`, `gross_status` = `PRESENT` or `MISSING` |
| `issueDate` | **yes** | Date `YYYY-MM-DD`, within `periodFrom`..`periodTo` (section 3.6) | accepted as *missing* | `issue_date` |
| `ksefNumber` | no | Text. The format is not validated. | missing | `ksef_number` (truncated to 64) |
| `documentType` | no | Text. Not validated. | missing | `document_type` (truncated to 20) |
| `issuerNip` | no | Text. Not validated as a NIP. | missing | `issuer_nip` (truncated to 32) |
| `buyerNip` | no | Text. Not validated as a NIP. | missing | `buyer_nip` (truncated to 32) |
| `netTotal` | no | Amount | missing | `net_total` |
| `vatTotal` | no | Amount | missing | `vat_total` |
| `postingState` | no | Value-mapped (section 3.5) | manifest fallback (section 3.6) | `posting_state` = `BUFFER`, `POSTED` or `UNKNOWN` |
| `direction` | no | Value-mapped | manifest fallback | `direction` = `INCOMING`, `OUTGOING` or `UNKNOWN` |
| `outOfKsefScope` | no | Value-mapped (section 3.5). `true`, `1`, `yes` → true; `false`, `0`, `no` → false; anything else rejects the row. | `false` | `out_of_ksef_scope` |

"Required" means **the manifest must map the column**. Only `externalId` and `currency` also need a non-empty value. An
empty `invoiceNumber`, `grossTotal` or `issueDate` is accepted and stored as *missing*.

Each value keeps its provenance path `column:<logicalName>` in the normalized document (`documents.normalized`). The
normalized document has `SchemaVersion = "invoiceos.erp-neutral/1"` and `ParserVersion = "ERP-NEUTRAL-1.0"`. Column
truncation applies only to the indexed database columns. The normalized JSON keeps the full parsed value.

### 3.4 Value formats

- **Text:** trimmed. A cell that is empty or only whitespace is *missing*.
- **Date:** `DateOnly.TryParseExact(value, "yyyy-MM-dd", InvariantCulture)`. For example, `2026-11-03` is accepted;
  `2026-11-3`, `03.11.2026` and date-times are invalid.
- **Amount** (`DecimalText.TryParseWithSeparator`):
  1. The value is trimmed. All U+0020 spaces and U+00A0 no-break spaces are removed anywhere in the value, so
     `1 234,56` is accepted. Other space characters, such as U+202F narrow no-break space, are not removed and make the
     amount invalid.
  2. If `decimalSeparator` is `","`:
     - any `.` makes the amount invalid. Mixed separators such as `1.234,56` are rejected, not guessed.
     - the `,` is then treated as the decimal point.
  3. The remaining text is parsed with the invariant culture and only `AllowLeadingSign | AllowDecimalPoint`. This
     means:
     - an optional leading `+` or `-` is allowed.
     - there are no thousands separators, no exponent and no parentheses.
     - at most 40 characters are allowed after the spaces are removed.
     - `1,` is read as `1` and `,5` as `0.5`.
     - negative amounts are accepted.
  4. The value is parsed into a .NET `decimal` without rounding. `net_total`, `vat_total` and `gross_total` are
     `numeric(18,2)` columns, so the value must be storable exactly (`StoredAmount`):
     - a value with a non-zero digit after the second decimal place (`1,005`) rejects the row with
       `AMOUNT_SCALE_EXCEEDED`. Trailing zeros are exact and accepted (`1,500` is `1.50`). Nothing is rounded.
     - a value whose absolute value exceeds `9999999999999999.99` rejects the row with `AMOUNT_OUT_OF_RANGE`.
- **Currency:** trimmed, then exactly 3 characters in `A`–`Z`. `pln` is rejected.

### 3.5 `valueMaps`

`valueMaps` is consulted only for `postingState`, `direction` and `outOfKsefScope`. Maps for any other key are
accepted and ignored. For those three columns:

1. If the cell is empty or only whitespace, there is no value and the manifest fallback applies (section 3.6). The map
   is not consulted.
2. Otherwise the cell is trimmed.
3. **If a map exists for that column:** the trimmed value is looked up by exact, case-sensitive key (`"Z"` does not
   match `z`).
   - If the key is found, the target value is used **verbatim**. It is not lower-cased.
   - If the key is not found, the value is *unmapped*.
4. **If no map exists for that column:** the trimmed value is lower-cased (invariant) and used directly.

The resolved value is then interpreted. Values are case-sensitive, because mapped targets are not lower-cased:

| Column | Accepted resolved values | Any other resolved value, including an unmapped one |
|---|---|---|
| `postingState` | `posted`, `buffer` | row rejected: `UNMAPPED_VALUE` (column `postingState`) |
| `direction` | `incoming`, `outgoing` | row rejected: `UNMAPPED_VALUE` (column `direction`) |
| `outOfKsefScope` | `true`, `1`, `yes` → `true`; `false`, `0`, `no` → `false` | row rejected: `UNMAPPED_VALUE` (column `outOfKsefScope`) |

A map target written as `"Posted"` (capital P) is therefore rejected with `UNMAPPED_VALUE`.

### 3.6 Fallback to manifest values and declared scope

| Column | Cell empty, or column not mapped |
|---|---|
| `postingState` | If `postingStates` lists exactly one distinct state, that state is used. Otherwise the state is `UNKNOWN`. |
| `direction` | The manifest `direction` if it is `incoming` or `outgoing`. If it is `both`, the direction is `UNKNOWN`. |
| `outOfKsefScope` | `false` |

Rows are checked against the scope the manifest declares; a row outside it is rejected, never accepted silently:

| Row value | Rejected when | Code |
|---|---|---|
| `issueDate` (present) | before `periodFrom` or after `periodTo` | `OUTSIDE_DECLARED_PERIOD` |
| `postingState` (resolved `posted`/`buffer`) | the state is not listed in `postingStates` | `POSTING_STATE_NOT_DECLARED` |
| `direction` (resolved `incoming`/`outgoing`) | the manifest direction is the other one (`both` allows either) | `DIRECTION_NOT_DECLARED` |

The period is interpreted as an **issue-date** range. A row with an empty `issueDate` is accepted with the date
*missing* (it cannot be placed in or outside the period). An ERP register selected by another date (for example,
posting or receipt date) must declare a period that covers the issue dates of its rows.

---

## 4. Row validation and rejection codes

Each row is checked in the order below. The **first** failure rejects the row, with one rejection per row. A rejected
row is not stored.

| # | Check | Code | `column` in the rejection |
|---|---|---|---|
| 1 | `externalId` is empty after trimming | `MISSING_REQUIRED` | `externalId` |
| 2 | `externalId` is longer than 200 characters | `VALUE_TOO_LONG` | `externalId` |
| 3 | `currency` is invalid or empty | `INVALID_CURRENCY` | `currency` |
| 4 | `grossTotal` is non-empty but not a valid amount / not storable exactly | `INVALID_AMOUNT` / `AMOUNT_SCALE_EXCEEDED` / `AMOUNT_OUT_OF_RANGE` | `grossTotal` |
| 5 | `issueDate` is non-empty but not `YYYY-MM-DD` | `INVALID_DATE` | `issueDate` |
| 6 | `issueDate` is outside `periodFrom`..`periodTo` | `OUTSIDE_DECLARED_PERIOD` | `issueDate` |
| 7 | `netTotal` is non-empty but invalid / not storable exactly | `INVALID_AMOUNT` / `AMOUNT_SCALE_EXCEEDED` / `AMOUNT_OUT_OF_RANGE` | `netTotal` |
| 8 | `vatTotal` is non-empty but invalid / not storable exactly | `INVALID_AMOUNT` / `AMOUNT_SCALE_EXCEEDED` / `AMOUNT_OUT_OF_RANGE` | `vatTotal` |
| 9 | `postingState` resolves to anything other than `posted` or `buffer` | `UNMAPPED_VALUE` | `postingState` |
| 10 | `postingState` is not listed in `postingStates` | `POSTING_STATE_NOT_DECLARED` | `postingState` |
| 11 | `direction` resolves to anything other than `incoming` or `outgoing` | `UNMAPPED_VALUE` | `direction` |
| 12 | `direction` contradicts the manifest `direction` | `DIRECTION_NOT_DECLARED` | `direction` |
| 13 | `outOfKsefScope` resolves to anything other than `true`/`1`/`yes`/`false`/`0`/`no` | `UNMAPPED_VALUE` | `outOfKsefScope` |
| 14 | `externalId` equals the identifier of an earlier **accepted** row | `DUPLICATE_EXTERNAL_ID` | `externalId` |

**Duplicate `externalId`.** Identifiers are compared ordinally after trimming. The duplicate check runs **last**, and
only accepted rows register their identifier. A row rejected for any other reason does not reserve its identifier: if
the first occurrence is rejected (for example, for an invalid currency) and a later row with the same identifier is
valid, the later row is accepted. Every row after an accepted one with the same identifier is rejected with
`DUPLICATE_EXTERNAL_ID`.

**Row numbers.** The `row` value in a rejection is the 1-based number of the non-blank data record. The header is not
counted and skipped blank lines are not counted. This is not the physical line number when the file has blank lines or
multi-line quoted fields.

**Rejection details** are kept for the first 1000 rejected rows only. `rows_rejected` and coverage use the full count
of rejected rows (sections 5 and 6).

### File-level errors

A file-level error stops the import. The import ends `FAILED` with the code as `error_code`.

| Code | Cause |
|---|---|
| `MANIFEST_REQUIRED`, `MANIFEST_UNSUPPORTED_FORMAT`, `MANIFEST_INVALID`, `MANIFEST_MISSING_COLUMN`, `MANIFEST_UNKNOWN_COLUMN` | manifest (section 2) |
| `CSV_EMPTY` | no header record |
| `CSV_COLUMN_NOT_FOUND` | a mapped header name is not present |
| `CSV_ENCODING_INVALID` | invalid UTF-8, UTF-16/UTF-32, or a NUL character (section 3.1) |
| `CSV_UNTERMINATED_QUOTE` | end of file inside a quoted field |
| `CSV_FIELD_TOO_LONG`, `CSV_TOO_MANY_COLUMNS`, `CSV_TOO_MANY_ROWS` | CSV limits (section 8) |

**A failed import leaves nothing downstream.** The worker sets a database savepoint after the manifest is accepted and
before the snapshot is created. If the CSV fails at any point (including after earlier batches of 1000 rows were
written), the worker rolls back to that savepoint: the snapshot and every document row written by this import are
removed, and only the `FAILED` import row (with `error_code`) and its `import.failed` audit entry are committed. A
failed import therefore never appears in reconciliation (latest completed ERP snapshot), month-end readiness
(`ERP_COVERAGE`), document lists, AI suggestions or data exports. The job itself completes (the failure is a validated
result), so it is not retried.

---

## 5. Coverage: `COMPLETE` vs `INCOMPLETE`

Coverage is decided in two steps.

**Parser (`ErpNeutralImporter.Summary()`).** The result is `COMPLETE` only when all of these hold:

- the manifest `completeness` is `complete`;
- `rowsRead == recordCount`, where `rowsRead` counts all non-blank data rows, including rejected ones;
- the SHA-256 of the file bytes equals `file.sha256` (case-insensitive);
- no rows were rejected (`RejectedCount`, the full count, not just the stored details).

Otherwise the result is `INCOMPLETE`.

**Worker (`ProcessErpAsync`).** The snapshot is `COMPLETE` only when the parser says `COMPLETE` **and** the number of
rows actually inserted equals the number the parser accepted. Otherwise it is `INCOMPLETE`, and `coverage_reason` is
the first of these that applies:

1. `FILE_HASH_MISMATCH`
2. `RECORD_COUNT_MISMATCH`
3. `ROWS_REJECTED`
4. `MANIFEST_DECLARES_PARTIAL`
5. `DUPLICATE_ROWS` (the database skipped an accepted row). Such rows are counted in `rows_rejected` and reported as
   one `DUPLICATE_ORIGINAL_ALREADY_IMPORTED` entry with a `count`.

The snapshot is first inserted as `UNKNOWN` / `IMPORT_IN_PROGRESS`. It is updated in the same transaction before
commit, so that state does not normally persist.

A hash or count mismatch does **not** stop the import. Valid rows are still inserted. Only the snapshot coverage shows
the problem. The import job `status` depends only on row rejections, so an import with a hash mismatch and no
rejected rows is `COMPLETED` with an `INCOMPLETE` snapshot.

**Snapshot fields** (`app.source_snapshots`, `source = 'ERP'`):

| Field | Value |
|---|---|
| `period_from`, `period_to` | from the manifest |
| `directions` | `incoming` → `{INCOMING}`, `outgoing` → `{OUTGOING}`, `both` → `{INCOMING,OUTGOING}` |
| `posting_states` | `postingStates`, upper-cased |
| `declared_count` | `recordCount` |
| `record_count` | rows actually inserted |
| `source_system` | `sourceSystem` (at most 100 characters, validated in section 2) |
| `original_object_id`, `manifest_object_id` | the stored files |

Every import creates a **new** snapshot. Earlier ERP snapshots and documents are not changed, and documents are not
deduplicated across imports.

---

## 6. Import job result

`app.import_jobs` is returned by `GET .../imports`.

| Field | Value |
|---|---|
| `status` | `COMPLETED` if no row was rejected, otherwise `COMPLETED_WITH_REJECTIONS`. `FAILED` for a file-level error (`error_code` set; no snapshot, see section 4). |
| `rows_read` | non-blank data rows read |
| `rows_accepted` | rows inserted |
| `rows_rejected` | **all** rejected rows (not capped): `rows_read = rows_accepted + rows_rejected` |
| `rejections` | JSON array with the details of at most the first 1000 rejected rows: `{ "row": n, "code": "...", "column": "..." }`. Values are never included. Rows skipped by the database as already imported are summarized as one `{ "row": null, "code": "DUPLICATE_ORIGINAL_ALREADY_IMPORTED", "column": null, "count": n }` entry when fewer than 1000 details are stored. |
| `snapshot_id` | the snapshot created by this import |

The stored `original_sha256` of each ERP document is the SHA-256 of the whole CSV file.

---

## 7. Example (synthetic)

**CSV.** The file is exactly the three lines below:

- UTF-8, no BOM;
- LF line endings, **with** a final LF;
- 308 bytes;
- SHA-256 `0a1ee0900f1b6681858754b8f998cdcd84aa2bd163a44bf472cdc5c9397613f9`, computed with `sha256sum`.

Any change to the bytes, such as CRLF line endings or a missing final newline, changes the hash.

```csv
id_dok;nr_ksef;numer;typ;nip_wystawcy;nip_nabywcy;data_wyst;waluta;netto;vat;brutto;stan;kierunek;poza_ksef
DEMO-0001;;FV/DEMO/2026/11/001;VAT;0000000000;9999999999;2026-11-03;PLN;1 000,00;230,00;1 230,00;Z;S;N
DEMO-0002;;FZ/DEMO/2026/11/017;VAT;9999999999;0000000000;2026-11-05;PLN;100,00;8,00;108,00;B;Z;N
```

**Manifest.** `recordCount` is 2 because the file has two data rows:

```json
{
  "format": "invoiceos.erp-neutral/1",
  "sourceSystem": "DEMO-ERP",
  "exportedAt": "2026-12-01T08:00:00+01:00",
  "periodFrom": "2026-11-01",
  "periodTo": "2026-11-30",
  "direction": "both",
  "postingStates": ["buffer", "posted"],
  "completeness": "complete",
  "recordCount": 2,
  "file": {
    "sha256": "0a1ee0900f1b6681858754b8f998cdcd84aa2bd163a44bf472cdc5c9397613f9",
    "encoding": "utf-8",
    "delimiter": ";",
    "decimalSeparator": ","
  },
  "columns": {
    "externalId": "id_dok",
    "ksefNumber": "nr_ksef",
    "invoiceNumber": "numer",
    "documentType": "typ",
    "issuerNip": "nip_wystawcy",
    "buyerNip": "nip_nabywcy",
    "issueDate": "data_wyst",
    "currency": "waluta",
    "netTotal": "netto",
    "vatTotal": "vat",
    "grossTotal": "brutto",
    "postingState": "stan",
    "direction": "kierunek",
    "outOfKsefScope": "poza_ksef"
  },
  "valueMaps": {
    "postingState": { "Z": "posted", "B": "buffer" },
    "direction": { "S": "outgoing", "Z": "incoming" },
    "outOfKsefScope": { "N": "false", "T": "true" }
  }
}
```

**Result.** This was checked by running `ErpNeutralImporter` from the built domain assembly on these exact files:

- 2 rows read, 2 accepted, 0 rejected; count and hash both match; coverage `COMPLETE`.
- `DEMO-0001`: direction `OUTGOING`, `POSTED`, gross `1230.00`, net `1000.00`, KSeF number *missing*.
- `DEMO-0002`: direction `INCOMING`, `BUFFER`, gross `108.00`.
- `out_of_ksef_scope` is `false` for both rows.

The NIPs `0000000000` and `9999999999` are deliberately fake; the importer does not validate NIPs.

---

## 8. Limits

| Limit | Value | Where | On violation |
|---|---|---|---|
| CSV upload size | 1 byte to 200 MiB (209,715,200 bytes) | `ImportService.MaxUploadBytes` | `400 FILE_SIZE_INVALID` |
| Manifest upload size | at most 5 MiB (5,242,880 bytes) | `ConnectEndpoints` | `400 MANIFEST_TOO_LARGE` |
| Request body, import endpoint | 206 MiB (200 MiB + 6 MiB) | `RequestSizeLimitAttribute` | HTTP 413 |
| Multipart body | 210 MiB; at most 64 form values | `FormOptions` in `src/Api/Program.cs` | request rejected |
| Upload rate | 30 requests per minute per user (fixed window) | `upload` rate-limit policy | `429` |
| Manifest JSON depth | 8 | `ErpManifest.JsonOptions` | `MANIFEST_INVALID` |
| Field length | 4096 characters after unquoting | `CsvLimits.MaxFieldLength` | `CSV_FIELD_TOO_LONG` |
| Fields per record | 200 (`CsvLimits.MaxColumns`): 200 fields are accepted, 201 are rejected | `CsvStreamReader` | `CSV_TOO_MANY_COLUMNS` |
| Records per file | 2,000,000, counting the header and blank lines | `CsvLimits.MaxRows` | `CSV_TOO_MANY_ROWS` |
| `externalId` | 200 characters | `ErpNeutralImporter` | `VALUE_TOO_LONG` |
| Amount text | 40 characters after removing spaces | `DecimalText.TryParseStrict` | `INVALID_AMOUNT` |
| Stored rejection details | 1000 | `ErpNeutralImporter.MaxRejectedDetails` | further details are dropped; `rows_rejected` still counts every rejected row |
| `sourceSystem` | 100 characters | `ErpManifest.MaxSourceSystemLength` | `MANIFEST_INVALID` |
| Stored column lengths | `ksef_number` 64, `invoice_number` 256, `document_type` 20, NIPs 32 | `DocumentWriter` | silently truncated in the indexed column (the normalized JSON is not truncated) |
| Stored amounts | `numeric(18,2)`: at most 2 decimal places, absolute value at most `9999999999999999.99` | `StoredAmount` | row rejected: `AMOUNT_SCALE_EXCEEDED` / `AMOUNT_OUT_OF_RANGE` |

The worker streams the CSV through a temporary file. Memory use is bounded by one record plus a batch of 1000
documents.

---

## 9. Behaviour not specified, or worth knowing

- `exportedAt` is parsed and otherwise ignored.
- Unknown manifest properties are ignored (a misspelt optional property is not detected).
- No check prevents `file.delimiter` from equalling `file.decimalSeparator`.
- `recordCount` has no sign or range check.
- `issuerNip` and `buyerNip` are not compared with the company's NIP. Every row is attributed to the company in the
  upload URL.
- Text columns longer than the indexed database columns (section 8) are truncated in those columns only; the
  normalized JSON keeps the full value.
