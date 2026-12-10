# Cost model: InvoiceOS Drop One (hosted, pooled profile)

Status: planning model built from **verified AWS unit prices** (see `infra/aws/README.md`, read 2026-12-09) and **measured**
resource use from the local benchmark (`docs/perf/benchmark-report.md`). Usage volumes, tenant mix and exchange rate are
**assumptions** and are labelled as such. Prices for customers (299 / 599 / 1 199 PLN net per month) are hypotheses
(`PlanCatalog.Version = PLANS-HYPOTHESIS-2026.1`); nothing here validates demand.

## 1. Fixed platform cost

The reference stack in `infra/aws` (eu-central-1, Multi-AZ RDS, 2 API tasks, 1 worker, 2 gateways, NAT, WAF, VPC endpoints,
S3, KMS, CloudWatch) is estimated at **≈ 784 USD / month** with verified unit prices and assumed usage. It is dominated by
fixed items that do not scale with documents:

| Item | USD / month | Share |
|---|---:|---:|
| RDS PostgreSQL db.m7g.large Multi-AZ + storage + backup | 330 | 42 % |
| Networking (NAT ×2, interface endpoints, public IPv4) | 181 | 23 % |
| Fargate (api ×2, worker 4 GB, gateways ×2) | 173 | 22 % |
| ALB + WAF | 46 | 6 % |
| Logs, alarms, secrets, KMS, ECR, S3 objects | 52 | 7 % |

Non-production levers (same README): single-AZ RDS (−160), one NAT (−42), ARM64 Fargate (≈ −20 % of Fargate).
A non-production environment is therefore roughly 550 USD / month.

## 2. Variable cost per document (measured, local hardware)

Measured on 4 vCPU Xeon 2.3 GHz, PostgreSQL 17 on the same machine (benchmark 2026-12-09):

| Quantity | Measured | Per document |
|---|---|---|
| FA(3) XML import (ZIP of 10 000 documents, 9.5 MB) | ≈ 600–670 documents/s, ≈ 8.5 worker CPU-s per 10 000 | ≈ 0.85 ms worker CPU |
| Neutral ERP import (100 000 rows) | ≈ 7 000 records/s | ≈ 0.02 ms worker CPU |
| Reconciliation, 100 000 KSeF-side + 100 000 ERP-side documents | 34.4 s, 13 worker CPU-s, peak RSS 1.34 GB | ≈ 0.07 ms worker CPU |
| Database size | 995 MB after 311 000 documents + 200 000 findings + events | ≈ 3.2 KB per document incl. indexes and findings |
| Original blobs | ≈ 1 KB per FA(3) document (compressed source) | ≈ 1 KB |

At the largest hypothesised plan (PRO: 300 companies × 300 documents = 90 000 documents / month) one office needs about
**80 worker CPU-seconds** of XML import per month, about **290 MB** of database growth per month and about **90 MB** of blobs.
Compute per office is negligible against the fixed stack; **database storage growth and retention are the variable cost that
matters**:

- RDS gp3 Multi-AZ storage: 0.274 USD per GB-month (verified) → ≈ 0.08 USD per month per PRO-sized office per month of retained
  history, accumulating. Ten years of retained PRO-sized history ≈ 35 GB ≈ 10 USD / month for that office.
- Backups double that order of magnitude depending on PITR window and snapshot retention.

## 3. Break-even (illustrative)

Let `R` be the USD→PLN rate. **No rate is asserted here**; the example below uses `R = 4.0` purely to show the arithmetic.

| Scenario | Fixed USD | Fixed PLN at R = 4.0 | Offices needed at 299 PLN | at 599 PLN | at 1 199 PLN |
|---|---:|---:|---:|---:|---:|
| Production stack only | 784 | 3 136 | 11 | 6 | 3 |
| Production + non-production | 1 334 | 5 336 | 18 | 9 | 5 |

Not included and likely larger than infrastructure at small scale: support time, MFA/IdP licences (managed OIDC provider not yet
chosen), payment-provider fees, independent security review and pentest, accounting/legal review, on-call staffing, VAT and
corporate overhead. The model therefore shows only that **infrastructure is not the constraint**; it does not show profitability.

## 4. Scaling thresholds (when the fixed stack stops being enough)

Derived from measurements, to be confirmed on the target hardware:

- **List/search latency**: p95 ≤ 110 ms per endpoint (73 ms overall) at 311 000 documents with 20 concurrent sessions on the local machine; the 500 ms target
  leaves headroom. Re-measure on RDS before raising the tenant count past the benchmarked volume.
- **Worker memory**: reconciliation holds both sides of a company-period in memory (peak 1.34 GB at 200 000 documents in the final run, 1.79 GB in a run that included a failed attempt).
  The Fargate worker is sized at 4 GB for this reason. A single company-period beyond ≈ 400 000 documents needs either a larger
  task or a streaming reconciliation (not implemented).
- **Database**: storage, not CPU, grows first (≈ 3.2 KB per document). db.m7g.large is adequate for the benchmarked volume;
  scale vertically before any sharding.

## 5. Assumptions to revisit with real data
- Monthly documents per company (300 assumed in `PlanCatalog.DocumentsPerCompanyAllowance`).
- Share of offices on each plan.
- Retention period per document class (legal review pending, `docs/privacy/data-inventory-and-retention.md`).
- Log volume (30 GB/month assumed; logs contain no payloads by design).
