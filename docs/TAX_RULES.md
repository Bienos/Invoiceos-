# Tax, legal and calendar rule register

Every rule that encodes Polish tax law, MF KSeF procedure or the statutory calendar is versioned in code and listed here.
**None of these rules has been approved by a qualified accountant, tax adviser or lawyer.** They are implemented from the
cited sources so the synthetic/DEMO workflows run end to end; using them with real data requires the approval recorded in
the last column (release checklist C2/C3). Scenarios outside a rule are blocked, never guessed.

| Rule id | Code | What it encodes | Source used | Unsupported → blocked | Approval |
|---|---|---|---|---|---|
| `PL-VAT-2026.1` | `src/Domain/Billing/InvoiceModel.cs` `TaxRuleSet` | Rate code → FA(3) fields `P_13_x`/`P_14_x`; VAT from the per-rate sum of net values; enabled rates 23, 8, 5, 0 KR, zw (zw requires exemption basis `P_19A`) | official `schemat_FA(3)_v1-0E.xsd` (vendor/ksef-api-schemas) for field mapping | 22, 7 (historical), 4/3 (taxi lump sum), 0 WDT, 0 EX, oo (reverse charge), np I, np II | pending: accountant/tax adviser |
| `ROUND-PLN-2DP-HALF-AWAY-v1` | `src/Domain/Common/Money.cs` `RoundingPolicy` | VAT rounded to full grosz, half a grosz and more away from zero | implementation choice documented for review | other currencies' rounding not used for issuance | pending: accountant/tax adviser |
| split payment threshold (in `PL-VAT-2026.1`) | `TaxRuleSet.SplitPaymentThresholdPln` | gross above 15 000 PLN requires an explicit Annex 15 declaration; the system never infers it | VAT Act threshold as commonly published; not re-verified against the consolidated act here | missing declaration → validation issue `ANNEX15_DECLARATION_REQUIRED` | pending: tax adviser |
| `OFFLINE-DEADLINES-2026.1` | `src/Domain/Billing/Lifecycle.cs` `OfflineDeadlineCalculator` | offline24 → next business day after issue; offline (unavailability) → next business day after its end; emergency → 7 business days after failure end; later failure announcement resets; total failure lifts the obligation | MF documentation "Tryby offline" (`ksef-api/tryby-offline.md` @ 5e35900a, dated 10.07.2025); MF worked example reproduced in `CommonTests` | unavailability/emergency without a declared outage → `OFFLINE_DECLARATION_REQUIRED` | pending: legal verification before LIVE |
| `CAL-PL-2026.1` | `src/Domain/Common/PolishBusinessCalendar.cs` | business day = Mon–Fri except statutory holidays (Easter-based movable feasts; 24 December from 2025) | Ustawa z 18 stycznia 1951 r. o dniach wolnych od pracy (consolidated text) incl. the 2025 amendment | — | pending: legal verification before LIVE |
| KOD I verification link | gateway / billing (see `VerificationLinkConformanceTests`) | MF QR verification URL for TEST and PROD | official `VerificationLinkService` in KSeF.Client 2.11.0 (identical output tested over 500 random inputs) | DEMO never yields an MF link; KOD II (certificate) not implemented | pending: re-verify on MF TEST |
| `PLANS-HYPOTHESIS-2026.1` | `src/Domain/Commercial/Plans.cs` | commercial plans 299 / 599 / 1 199 PLN net monthly, 300 documents per included company | product hypothesis, not a legal rule; see `docs/perf/cost-model.md` | — | product owner |

## Process for changing a rule
1. New version id (never edit the meaning of an existing id); old documents keep the id they were produced with.
2. Cite the source (document, version/commit, date read) in the code comment and in this table.
3. Unit tests for the changed cases, including the source's own worked examples where they exist.
4. Approval by the qualified reviewer named in the table before the rule is enabled for real (non-DEMO) companies.
