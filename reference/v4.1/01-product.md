# 01 — Product strategy and research synthesis

## Decision
Build a read-only accounting operations and assurance layer for Polish bookkeeping firms, not a replacement ERP. Working name InvoiceOS Guard. The wedge is a month-end completeness/reconciliation report: what KSeF received, what ERP recorded, what does not match, and what needs action. Second product is approved, reproducible accounting suggestions; third is controlled billing. The market gap is an hypothesis, not a claim of uniqueness.

### Competitive evidence (8 Dec 2026)
| Competitor | Publicly documented | Implication | Verify in demo |
|---|---|---|---|
| SaldeoSMART | KSeF, purchase categorization, dimensions, bank reconciliation, ERP integration, tier/credit pricing [S12] | Generic automation and multi-ERP are not unique | Export scope, reconciliation across ERP states, rule replay, full cost at 50/100/300 firms, deployment/data control |
| Scanye | KSeF workflows for offices, client sharing, free trial/guarantee terms, pricing by segment [S13] | UX and onboarding must beat actual daily workflows | Time to first useful report, failure visibility, detailed reconciliation, access model |
| Symfonia AI Dekret | Chart-of-accounts/history, deterministic+AI steps, explanations, buffer, review [S14] | Do not claim explainable AI as novelty | Independent control of other ERP, regression tests, no-AI workflow, costs |
| Taxxo | AI classification and transaction/invoice matching including ambiguous payments [S15] | Reconciliation alone is not unique | Connectors, write permissions, confidence, no-AI/local deployment, benchmark |
| Comarch Optima | XML import/export and distributed document exchange [S16] | Potential first connector, not assume a universal write API | Actual export of posting status and references, license, version, reconciliation evidence |
| InsERT, wFirma, Fakturownia, inFakt | Additional important competitors from earlier discussion; not independently rebenchmarked here | Do not compete on generic invoicing | Obtain product demonstrations and current quote |

A third-party comparison lists Scanye at 559 PLN/mo annual equivalent for 20 clients + 8 PLN/additional client, as of 16 Sep 2026 [S17]. At 100 clients that is 1,199 PLN/month before options, taxes unclear. Verify directly. This is not a like-for-like comparison. Previous conversational financial figures and review scores were not independently re-audited here; do not put them in a pitch. No firsthand interviews or representative sentiment dataset. Hypotheses about trust, cost and usability must be tested rather than presented as market statistics.

## ICP and paid job-to-be-done
Office owner / accounting team lead, 5–30 staff, 50–300 active companies, established ERP (initial candidate Optima). Recurring month-end checks, clients with missing documents, repeated manual matching. Buying trigger: high exception load, multiple staff checking same sources, expensive month-end bottleneck. User is accountant, buyer is owner, approver may be IT/security/client data controller. Start with one ERP and one accounting office workflow, not all taxes.

## P0: first vertical slice (no live writes)
- Two-level workspace (office, company), named membership, company grants, read-only role, security admin without document visibility by default.
- Import synthetic or manually selected FA(3) XML after authoritative schema implementation, plus defined neutral ERP CSV manifest. Keep source scope, version and completeness visible.
- Compare exact KSeF number, source invoice id, dates, currency and totals where meaningful. Show missing-in-ERP, not-found-in-KSeF (scope-limited), possible duplicate, mismatch, ambiguous, excluded, incomplete coverage. No accusation of tax violation.
- Reconciliation inbox across companies; accountant opens evidence side-by-side, labels resolution or dismisses with reason; filters, keyboard navigation, export with authorization.
- Audit events, source freshness and coverage report, historical replay in a dry-run, no production data until pilot gates passed.
- Only then implement official KSeF read connector for authorized TEST. For Optima prove actual supported export contains fields; generic CSV first. No direct writes into ERP databases.

### P1, after paid validation
Controlled rule proposals scoped to company; versioned rules and rule impact preview; ERP connector for import/export to a review buffer via vendor-supported route; authorization and posting confirmation. Controlled bank statement import; partial payments, refunds, split payment and many-to-many matches. No payment initiation. JPK input later only after checking schema and applicability; not filing.

### P2, after independent sign-off
Billing API, recurring invoices, batch submission and status reconciliation, corrections, offline scenarios and legal deadlines, separately authorized write gateway. Optional AI text classification under explicit policy and separate evaluation. BYOC/local data plane only after buyer demand and deployment economics validated.

### Explicitly excluded from MVP
Full accounting ledger, tax advice and filing, payroll, bank payment initiation, customer-wide AI learning, autonomous agents, chat interface, broad no-code builder, multi-country e-invoicing, mobile native app, on-prem product, multi-cloud, general enterprise analytics. Do not quietly implement these.

## UX: Polish-first, keyboard-first, accessible
Use same-origin SPA with accessible components, high contrast, WCAG 2.2 AA target, no decorative charts that obscure operational status. Desktop first, responsive read/review. Main page: period / company filter, data coverage badge, missing records, mismatches, oldest unresolved exception, source freshness. Always show "last successful sync", complete vs incomplete, expected scope and timezone. Empty state != all good. Never use green "compliant" claims from partial data.

Exception view: table, stable sort, quick filters, side-by-side source fields and evidence; source document displayed safely (no untrusted HTML), original download gated separately; "mark reviewed" requires reason and never changes ERP. Bulk acknowledge only same company, same low-risk issue type, bounded size, preview and confirm; do not hide unresolved issues. Show timestamps, rule version, source links, exact difference. Use virtualized lists or server-side pagination only when needed. Distinguish source, derived value, recommendation and confirmed external result. Respect keyboard/screen reader, locale dates and money; no ambiguous color-only status.

Onboarding: create office -> invite accountant -> create company -> upload synthetic demonstration -> configure supported export scope -> first report -> review false positives -> only after security/commercial approvals connect real read-only access. Trust before automation.

## Commercial experiment
Price hypothesis: 299 PLN/mo up to 30 active companies, 599 up to 100, 1,199 up to 300; annual option after pilots. Fair-use volume tiers defined transparently; no unpredictable credits for base KSeF sync. No promises of unlimited throughput under rate limits. Private deployments quoted separately; do not subsidize manual support. Trial: synthetic demo first, then DPA-covered local or isolated read-only pilot with defined scope. Offer a paid setup if mappings cost material staff time.

Example 100-client office: 10,000 docs × 2 min baseline = 333h; if actual reduction 30%, 100h × 60 PLN/h = 6,000 PLN recovered capacity, not cash savings. Validate baseline via time study; include exception resolution, installation, false-positive cost, review and support. At 599 PLN × 100 paid offices = 59,900 PLN MRR, not forecast.

Discovery: 15–25 interviews, at least 5 live workflow walkthroughs without receiving documents in unapproved channels, demo competitors on synthetic fixtures, 3 paid design partners. Ask how they prove all invoices are recorded, handle non-KSeF records, find duplicates, close month, correct mistakes, which exports exist, who bears liability, how data access is approved and what they pay today. Measure total cost and time, not stated enthusiasm. Do not upload client invoices in sales demo or to Claude.

Go/no-go hypothesis: 3 offices pay for a bounded pilot, repeat month-end use, median 30% reduction of target manual work including review, onboarding under 2 hours after export availability, acceptable false positives (agree by category), no unresolved critical security/accounting errors. If not, change wedge or stop; don't expand to full ERP. Validate competitor price/feature matrix with signed dated demo notes. Distribution: vendor-authorized ERP integrators, accounting associations, referrals, educational demos; never misrepresent certification or association partnership.

## Allocation of engineering effort (first release)
35% domain correctness/reconciliation and data tests; 25% security/privacy/isolation; 20% integration reliability; 15% UX/onboarding; 5% operating cost/observability. Illustrative planning weights, adjust after spike. AI integration 0% until proven need. Human accountant + tax reviewer, security engineer and lead backend engineer mandatory before pilot. Claude accelerates implementation; it does not replace reviewers.
