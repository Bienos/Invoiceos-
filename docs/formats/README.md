# InvoiceOS file formats

These documents describe exactly what the current code accepts and produces. Where the code does not define a
behaviour, the documents say so. Each document names its source files and explains its own limits.

| Document | Direction | Import `kind` / endpoint | Format id (constant) |
|---|---|---|---|
| [erp-neutral-v1.md](erp-neutral-v1.md) | ERP → InvoiceOS | `ERP_NEUTRAL` (CSV + JSON manifest) | `invoiceos.erp-neutral/1` (`ErpManifest.FormatId`), parser `ERP-NEUTRAL-1.0` |
| [bank-statements.md](bank-statements.md) | bank → InvoiceOS | `BANK_CSV`, `BANK_CAMT053` | `invoiceos.bank-neutral/1` (`BankNeutralCsvParser.FormatId`); camt.053.001.02 / .08 (`Camt053Parser.SupportedNamespaces`) |
| [orders-csv.md](orders-csv.md) | orders → draft invoices | `ORDERS_CSV` | none |
| [posting-confirmation.md](posting-confirmation.md) | InvoiceOS → ERP buffer file; ERP → InvoiceOS confirmation | `POST .../postings/exports`; `POSTING_CONFIRMATION` | `invoiceos.posting-neutral/1` (`PostingService.ExportFormat`) |
| [chart-of-accounts-csv.md](chart-of-accounts-csv.md) | chart of accounts → draft chart version | `POST .../charts/csv` | none |

## Vendor and bank-specific formats are not implemented

These are InvoiceOS's own interchange formats. Vendor-specific ERP formats, for example Comarch Optima, enova or
Symfonia native exports, are **not implemented**. Neither are bank-specific statement formats beyond the neutral bank
CSV and camt.053.001.02/.08, for example MT940 dialects. All of these fail closed.

They fail closed in these ways:

- **Unknown import kind.** Only the six kinds `MANUAL_XML`, `ERP_NEUTRAL`, `BANK_CAMT053`, `BANK_CSV`, `ORDERS_CSV` and
  `POSTING_CONFIRMATION` are accepted. Any other `kind` is refused with `400 IMPORT_KIND_UNSUPPORTED`.
- **ERP manifest.** A manifest whose `format` is not `invoiceos.erp-neutral/1` fails the import with
  `MANIFEST_UNSUPPORTED_FORMAT`.
- **ERP_VENDOR connections.** The database allows the connection kind `ERP_VENDOR`, but the API only creates
  `KSEF_READ` and `KSEF_WRITE` connections. Any other kind gets `400 KIND_INVALID`.
- **Other bank files.** A camt.053 document in another namespace or version fails with `BANK_FORMAT_UNSUPPORTED`. A
  non-XML file uploaded as `BANK_CAMT053` fails with `XML_REJECTED`. A file uploaded as `BANK_CSV` without the six
  neutral headers fails with `CSV_COLUMN_NOT_FOUND`.

`GET /api/system/capabilities` returns a hard-coded `CapabilityStatus(Key, Mode, Available, Reason)` entry for each
area (`src/Api/Endpoints/OfficeEndpoints.cs`):

| `key` | `mode` | `available` | `reason` (verbatim) |
|---|---|---|---|
| `erp.vendor_formats` | `DISABLED` | `false` | "Formaty producentów ERP wymagają licencjonowanej specyfikacji — obsługiwany jest format neutralny invoiceos.erp-neutral/1." |
| `bank.formats` | `LIVE` | `true` | "camt.053 (zaksięgowane wpisy) i neutralny CSV; bez inicjowania płatności." |

Both entries are constants, not derived from configuration. `bank.formats` describes what *is* supported; it does not
list unsupported bank formats.

## Common import pipeline

The kinds `ERP_NEUTRAL`, `BANK_CSV`, `BANK_CAMT053`, `ORDERS_CSV` and `POSTING_CONFIRMATION` share one pipeline:

1. **Upload.** `POST /api/o/{officeId}/c/{companyId}/imports` with multipart fields `kind`, `file` and an optional
   `manifest`. The uploaded files are stored encrypted as immutable originals, and an `app.import_jobs` row and a
   worker job (up to 3 attempts) are created in the same transaction. The response is `{ "id": "<import id>" }`.
2. **Processing.** The worker parses the file. Each job runs in one database transaction. A replay of an import that
   already ended (`COMPLETED`, `COMPLETED_WITH_REJECTIONS` or `FAILED`) does nothing.
3. **Results.** `GET /api/o/{officeId}/c/{companyId}/imports` returns, for the last 100 imports:

   | Field | Meaning |
   |---|---|
   | `status` | `QUEUED`, `RUNNING` (set by bank imports only), `COMPLETED`, `COMPLETED_WITH_REJECTIONS` or `FAILED` |
   | `errorCode` | set when the import `FAILED` |
   | counts | `rowsRead`, `rowsAccepted`, `rowsRejected` |
   | `rejections` | A **string** containing the JSON array `[{row, code, column}]` (`ImportJobDto.Rejections` is `rejections::text`). Values are never included. |

   At most 1000 rejection entries are stored. For `ERP_NEUTRAL`, `BANK_CSV` and `BANK_CAMT053`, `rowsRejected` counts
   **every** rejected row or entry, so `rowsRead = rowsAccepted + rowsRejected` even when more than 1000 were rejected.
   For `ORDERS_CSV` and `POSTING_CONFIRMATION`, `rowsRejected` also counts every rejection, including those beyond the
   1000 stored. For `ORDERS_CSV` it counts row- and order-level rejections while `rowsAccepted` counts created drafts
   (orders), so the identity above does not hold there.
4. **Failures.**
   - **Domain errors** (`CSV_*`, `MANIFEST_*`, `XML_REJECTED`, ...) fail the import with that code, once, without a
     retry. Malformed manifests, invalid encodings and malformed CAMT dates are domain errors or entry issues, never
     unexpected exceptions.
   - **ERP failure atomicity.** A failed `ERP_NEUTRAL` import leaves no snapshot and no documents: everything it wrote
     is rolled back to a savepoint, and only the `FAILED` import row and its audit entry remain
     ([erp-neutral-v1.md §4](erp-neutral-v1.md#file-level-errors)).
   - **Unexpected exceptions** are retried. After the last attempt the import ends `FAILED` with
     `UNEXPECTED_<EXCEPTIONTYPE>`.

All CSV imports use `CsvStreamReader`. Its rules are described in
[erp-neutral-v1.md §3.2](erp-neutral-v1.md#32-csv-syntax-csvstreamreader):

- RFC 4180-style quoting;
- LF, CRLF or a lone CR ends a record;
- limits from `CsvLimits`: 4096 characters per field, 200 fields per record (201 are rejected), and 2,000,000
  records.

ERP and bank CSV files are decoded as strict UTF-8 (`StrictUtf8TextReader`): one UTF-8 BOM is allowed; invalid UTF-8,
UTF-16/UTF-32 and NUL characters fail with `CSV_ENCODING_INVALID`. Amounts stored in `numeric(18,2)` columns
(ERP and manual FA(3) XML document totals, bank transaction amounts) are never rounded: values with more than 2
significant decimal places or beyond `9999999999999999.99` are rejected (`AMOUNT_SCALE_EXCEEDED` /
`AMOUNT_OUT_OF_RANGE`, bank: `BANK_AMOUNT_SCALE_EXCEEDED` / `BANK_AMOUNT_OUT_OF_RANGE`).

Upload limits for the import endpoint:

- 1 byte to 200 MiB per file;
- manifest up to 5 MiB;
- request body up to 206 MiB, multipart up to 210 MiB, 64 form values;
- 30 uploads per minute per user.
