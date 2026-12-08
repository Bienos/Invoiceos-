# Sales orders CSV (`ORDERS_CSV`): orders to draft invoices

**Source of truth:** `src/Infrastructure/Features/Billing/BillingServices.cs`:
- `OrderImportProcessor`, with `MaxOrders = 5000`;
- `InvoiceService.CreateDraftAsync`, `CheckRefsAsync` and `Normalize`.

Also `src/Domain/Billing/InvoiceModel.cs` (`TaxRuleSet`, `VersionId = "PL-VAT-2026.1"`), `src/Domain/Imports/CsvStreamReader.cs`,
`src/Domain/Common/Money.cs`, and `src/Infrastructure/Features/Connect/DocumentServices.cs` (`ImportService`).

The format has no format identifier or parser version constant.

The import only creates **draft** VAT invoices (`source = 'ORDER_CSV'`). Nothing is numbered, validated, approved or
sent to KSeF by the import.

---

## 1. Upload

`POST /api/o/{officeId}/c/{companyId}/imports` (multipart form) with `kind = ORDERS_CSV` and `file` = the CSV. The
file is stored as content type `text/csv`.

- **Permission:** `InvoicesEdit`. The company must be writable (no kill switch) and the subscription must have the
  `Write` capability.
- **Processing:** the worker job is `import.orders`. The whole decrypted file is loaded into memory.
- **Number series:** before reading the file, the worker looks for an **active number series of kind `Vat`**. If there
  is none, the import ends `FAILED` with `SERIES_REQUIRED`. If there are several, the oldest by `created_at` is used
  for every draft.

---

## 2. File syntax

| Property | Value |
|---|---|
| Encoding | `StreamReader` with `Encoding.UTF8` and BOM detection. The UTF-8 BOM is skipped, and UTF-16/32 BOMs are also detected. **Invalid UTF-8 bytes are replaced with U+FFFD, not rejected** (this differs from the ERP and bank CSV parsers). |
| Delimiter | `;` (fixed) |
| Quoting and line breaks | `CsvStreamReader`: see [erp-neutral-v1.md §3.2](erp-neutral-v1.md#32-csv-syntax-csvstreamreader) |
| Blank lines | **Not skipped.** An empty line becomes a row with an empty `order_id` and is rejected with `ORDER_ID_INVALID`. |

### Header

The first record is the header. Each header cell is trimmed and **lower-cased**, so matching is case-insensitive. All
ten names below must be present, in any order:

```
order_id;customer_ref;issue_date;sale_date;description;unit;quantity;unit_net_price;vat_rate;currency
```

- If the file is empty or any name is missing, the import ends `FAILED` with `ORDER_HEADER_INVALID`.
- Extra columns are ignored. If a name is repeated, the first occurrence is used.
- Cells missing at the end of a short row are read as empty strings.
- Every cell is trimmed before it is checked.

---

## 3. Columns

| Column | Rule | Row rejection code |
|---|---|---|
| `order_id` | 1–100 characters. Groups rows into one invoice. Comparison is ordinal and case-sensitive, so `A1` and `a1` are different orders. | `ORDER_ID_INVALID` |
| `customer_ref` | Free text, not checked per row. Resolved per order (section 5). | — (order-level `CUSTOMER_NOT_FOUND`) |
| `issue_date` | `YYYY-MM-DD` (exact, invariant) | `DATE_INVALID` (column `issue_date`) |
| `sale_date` | `YYYY-MM-DD` | `DATE_INVALID` (column `sale_date`) |
| `description` | 1–512 characters | `DESCRIPTION_INVALID` |
| `unit` | Used if it is 1–20 characters. **If it is empty or longer than 20 characters, `szt.` is used silently.** | — |
| `quantity` | Every `,` is replaced by `.`, then the value is parsed strictly with the invariant culture (see the note below). Must be **> 0**. | `QUANTITY_INVALID` |
| `unit_net_price` | Parsed the same way. Must be **>= 0**. | `PRICE_INVALID` |
| `vat_rate` | One of the supported rate codes (section 4). Exact and case-sensitive. | `VAT_RATE_UNSUPPORTED` |
| `currency` | Not checked per row. The first row's value is upper-cased and used for the order. It is validated when the draft is created (`CURRENCY_INVALID`). | — (order-level) |

**Number parsing (`quantity`, `unit_net_price`).** Both `1,5` and `1.5` are accepted. Spaces are not removed, so
`1 000` is invalid. `1.234,5` becomes `1.234.5`, which is invalid. An optional leading `+` or `-` is allowed. There is
no exponent and at most 40 characters. The import does not limit decimal places. Invoice validation later reports
`QUANTITY_PRECISION` (more than 6 decimals) and `PRICE_PRECISION` (more than 8 decimals).

**Check order.** Rows are checked in this order:
1. `order_id`
2. `issue_date`
3. `sale_date`
4. `quantity`
5. `unit_net_price`
6. `vat_rate`
7. `description`
8. header consistency (section 5)

Only the first failure is reported for a row. A rejected row is skipped.

---

## 4. Accepted VAT rate codes

The codes come from `TaxRuleSet.Current.Rates` (`PL-VAT-2026.1`). A code is accepted only if it exists **and** has
`SupportedForIssuance = true`:

| Accepted | Rejected with `VAT_RATE_UNSUPPORTED` |
|---|---|
| `23`, `8`, `5`, `0 KR`, `zw` | `22`, `7`, `4`, `3`, `0 WDT`, `0 EX`, `oo`, `np I`, `np II`, and any unknown text such as `23%` or `ZW` |

Some codes are accepted by the import but blocked later, at invoice validation:

- **`zw`:** validation requires an exemption basis (`EXEMPTION_BASIS_REQUIRED`). The CSV has no column for it, so a
  draft with `zw` lines must be edited before it can be validated.
- **Non-`PLN` currencies:** validation blocks them with `UNSUPPORTED_SCENARIO_FOREIGN_CURRENCY`.

`TaxRuleSet` notes that it needs accountant or tax-adviser approval before it is used with real data.

---

## 5. Grouping rows into invoices

- **One draft invoice per distinct `order_id`.** The rows of an order do not need to be next to each other.
- **The first accepted row of an order** sets the order's `customer_ref`, `issue_date`, `sale_date` and `currency`.
- **Later rows of the same order** must have:
  - the same `issue_date`;
  - the same `customer_ref` (exact);
  - the same `currency` (case-insensitive).

  Otherwise the row is rejected with `ORDER_HEADER_INCONSISTENT` (column `order_id`) and the line is dropped.
  **`sale_date` is not compared:** a later row with a different `sale_date` is accepted, and the first row's
  `sale_date` is used.
- **Partial orders.** A rejected row does **not** stop its order. The draft is created from the order's remaining
  valid lines. Check the import's rejections before using the drafts.
- **Line order.** Lines keep their file order.
- **Order limit.** The file may contain at most **5000** distinct orders. The row that would start order 5001 is
  rejected with `TOO_MANY_ORDERS` (column `null`) and **reading stops**: later rows are neither processed nor counted.
  Orders collected up to that point are still created.

**Customer lookup (per order).** The order's `customer_ref` is matched against the company's **active** customers where
`external_ref = customer_ref` **or** `nip = customer_ref`. An `external_ref` match takes priority. If nothing matches,
the order is rejected with `CUSTOMER_NOT_FOUND`. The rejection `row` is the order's first row and the column is
`customer_ref`.

**Draft creation** (`InvoiceService.CreateDraftAsync`) sets these fields:

| Field | Value |
|---|---|
| series | the series from section 1 |
| customer | the customer found by the lookup |
| `issue_date`, `sale_date`, `currency` | from the order |
| lines | description, unit, quantity, unit net price, VAT rate code |
| `IssuanceMode` | `Online` |
| due date, bank account, exemption basis, issue place, Annex 15 declaration | empty |

If draft creation fails with an application error, the order is rejected with that error's code. The rejection `row`
is the order's first row and the column is `null`. These codes can occur:

| Code | Cause |
|---|---|
| `DUPLICATE_SOURCE` | the order was already imported (section 6) |
| `CURRENCY_INVALID` | the currency is not 3 ASCII capital letters, for example if it is empty |
| `LINES_INVALID` | the order has more than 1000 lines |

---

## 6. Idempotency and duplicates

- **Each draft is keyed** by `source = 'ORDER_CSV'` and `source_key = 'order:' + order_id`, under the unique index
  `invoices_source_key_uq (tenant_id, company_id, source, source_key)`.
- **Re-importing an `order_id`** that already produced an invoice for the company is rejected with
  `DUPLICATE_SOURCE`. This applies whether the order came from the same file or an earlier import, and it holds
  regardless of the order's content. No existing invoice is changed.
- **Within one file,** repeated `order_id` rows are lines of the same order, not duplicates.
- **Job replay:** if the import job already ended (`COMPLETED`, `COMPLETED_WITH_REJECTIONS` or `FAILED`), a replay
  does nothing.
- **Atomicity:** the import runs in one database transaction. An unexpected error rolls the whole import back. After 3
  attempts it ends `FAILED`, and the error code becomes the import's `error_code`.

---

## 7. Result

| Field | Value |
|---|---|
| `rows_read` | Data records read, including blank and rejected rows. It stops at the `TOO_MANY_ORDERS` row. |
| `rows_accepted` | **Number of draft invoices created.** These are orders, not rows. |
| `rows_rejected` | Number of stored rejection entries. At most 1000 are stored. |
| `rejections` | `{ "row": n, "code": "...", "column": "..." or null }`. Row rejections come first, in file order, then order-level rejections. `row` is the physical record number, with the header as row 1. |
| `status` | `COMPLETED` if there are no rejection entries, `COMPLETED_WITH_REJECTIONS` if there are, `FAILED` for `SERIES_REQUIRED`, `ORDER_HEADER_INVALID` or a CSV-limit error |
| snapshot | none: order imports do not create a source snapshot |

---

## 8. Example (synthetic)

```csv
order_id;customer_ref;issue_date;sale_date;description;unit;quantity;unit_net_price;vat_rate;currency
ZAM-DEMO-0001;DEMO-KLIENT-01;2026-12-01;2026-11-30;Usługa wdrożeniowa DEMO;godz.;12,5;150,00;23;PLN
ZAM-DEMO-0001;DEMO-KLIENT-01;2026-12-01;2026-11-30;Dojazd DEMO;km;84;1.15;23;PLN
ZAM-DEMO-0002;DEMO-KLIENT-02;2026-12-02;2026-12-02;Książka DEMO;szt.;3;40;5;pln
```

Assume active customers with `external_ref` values `DEMO-KLIENT-01` and `DEMO-KLIENT-02`, and an active `Vat`
series. The import then creates two drafts:

- **`order:ZAM-DEMO-0001`:** two lines at 23%, quantity 12.5 × 150.00 and 84 × 1.15.
- **`order:ZAM-DEMO-0002`:** one line at 5%. The currency `pln` from the first row is upper-cased to `PLN`.

The result is `rows_read = 3`, `rows_accepted = 2`. Uploading the same file again gives two `DUPLICATE_SOURCE`
rejections.

---

## 9. Limits

| Limit | Value | Where |
|---|---|---|
| Upload size | 1 byte to 200 MiB (`400 FILE_SIZE_INVALID`) | `ImportService.MaxUploadBytes` |
| Request body / multipart | 206 MiB per request (HTTP 413 above it); multipart 210 MiB; 64 form values | `ConnectEndpoints`, `src/Api/Program.cs` |
| Upload rate | 30 per minute per user (`429`) | `upload` rate-limit policy |
| Field length | 4096 characters (`CSV_FIELD_TOO_LONG`) | `CsvLimits` |
| Fields per record | nominal 200. 201 are accepted in practice and 202 are rejected (`CSV_TOO_MANY_COLUMNS`). | `CsvLimits`, `CsvStreamReader` |
| Records | 2,000,000 including the header (`CSV_TOO_MANY_ROWS`) | `CsvLimits` |
| Orders per file | 5000 (`TOO_MANY_ORDERS`, then reading stops) | `OrderImportProcessor.MaxOrders` |
| Lines per order | 1000 (`LINES_INVALID`) | `CheckRefsAsync` |
| `order_id` | 100 characters | `OrderImportProcessor` |
| `description` | 512 characters | `OrderImportProcessor` |
| `unit` | 20 characters (longer values are replaced by `szt.`) | `OrderImportProcessor` |
| Number text | 40 characters | `DecimalText.TryParseStrict` |
| Stored rejection entries | 1000 | `OrderImportProcessor` |

A CSV-limit violation is a domain error raised outside the processor's checks. It fails the job permanently, and the
import ends `FAILED` with that code.

---

## 10. Behaviour not specified, or worth knowing

- `issue_date` and `sale_date` are not checked against each other or against the supported range during import.
  Invoice validation later applies `DATES_INVALID` when the sale date is more than 366 days after the issue date, or
  the issue year is before 2026.
- The draft's currency is not checked against the customer, and the line values are not checked against any catalog.
- The behaviour for an empty `customer_ref` is not specified by the parser. It is passed to the lookup unchanged.
