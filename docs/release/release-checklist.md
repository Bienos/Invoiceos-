# Release checklist: InvoiceOS Drop One

This checklist gates a production release. It is not a development pause: engineering continues while items are open.
A box is ticked only with linked evidence (CI run, signed review, drill record). Today **no production release is authorized**;
the state column records what this repository can show as of 2026-12-09.

Legend: ✅ evidence in repository · 🟡 partially evidenced · ⛔ external / not done · — not applicable yet

## A. Build and supply chain
| # | Gate | State | Evidence / owner |
|---|---|---|---|
| A1 | Clean restore with lockfiles (`--locked-mode`), .NET build with analyzers as errors | ✅ locally | `BUILD_STATUS.md`; CI job `dotnet` (green on GitHub, run 48456350835, 2026-12-10) |
| A2 | Unit + integration tests green on the release commit | 🟡 green locally | CI run on the tagged commit required |
| A3 | Web lint, typecheck, Vitest, production build | ✅ locally | CI job `web` |
| A4 | Playwright E2E journey green against Compose | ✅ locally (7/7) | `web/e2e/journey.spec.ts`; not yet in CI |
| A5 | Dependency vulnerability scan (NuGet, npm), container image scan, IaC scan (trivy) — no unaccepted High/Critical | 🟡 configured | CI jobs `security`, `images`, `codeql`, `dotnet` (vulnerable NuGet), `web` (npm audit); `.trivyignore` |
| A6 | SBOM (CycloneDX) produced for every image and attached to the release | 🟡 configured | CI jobs `security` (source SBOM) and `images` (per-image SBOM) |
| A7 | Images built once, signed/immutable digest, promoted (not rebuilt) between environments | ⛔ | release workflow to be created in the deployment account |
| A8 | Migrations reviewed by a second engineer; forward-only; dry run on a restored copy of production | ⛔ | `docs/operations/runbooks.md` §3 |

## B. Security and privacy
| # | Gate | State | Evidence / owner |
|---|---|---|---|
| B1 | Threat model reviewed; every High finding fixed or time-boxed exception signed | 🟡 | `docs/security/threat-model.md` §4 (G-2, F-6 open; G-4 anchored to S3 Object Lock, residual ≤ 1 h window; F-8, F-10 fixed; anchor retention period needs legal sign-off) |
| B2 | Independent penetration test of the deployed staging stack (scope §5 of the threat model) | ⛔ | external vendor |
| B3 | Cryptographic review of `ObjectCipher`, `SealingKeyRing`, `MasterKeyXmlEncryptor`, KMS usage | ⛔ | external reviewer |
| B4 | Production uses KMS master key (`Platform:KmsKeyId`) and an absence-proof delay ≥ 30 min; process refuses to start otherwise | ✅ code + test | `ProductionGuards`, `ProductionGuardsTests` |
| B5 | Managed OIDC IdP with enforced MFA configured; Dev auth impossible in Production | 🟡 Keycloak verified locally | `AuthSetup.cs`; production IdP choice open |
| B6 | Tenant isolation suite (API, DB, jobs, storage, exports) green | ✅ locally | `TenantIsolationTests`, `ApiWorkflowTests`, `StorageTests`, `WebhookInboxTests` |
| B7 | DPA, subprocessor list, retention schedule approved by counsel; RODO/GDPR review | ⛔ drafts only | `docs/privacy/dpa-draft.md`, `docs/privacy/data-inventory-and-retention.md` |
| B8 | Retention/erasure jobs implemented (blobs, jobs table, offboarding) | ⛔ | gaps G-2, OPS-6 |
| B9 | No secrets in repository/CI logs; secret scanning enabled on the repository | 🟡 | CI uses no production secrets; GitHub secret scanning to be enabled by repo admin |

## C. Financial and legal correctness
| # | Gate | State | Evidence / owner |
|---|---|---|---|
| C1 | KSeF SDK adapter executed against MF TEST with an authorized test NIP: auth, sync, export, interactive + batch send, UPO, error codes | ⛔ no credentials | `BUILD_STATUS.md` "Unavailable integrations" |
| C2 | FA(3) output reviewed by a qualified accountant on representative cases; tax treatments approved | ⛔ | XSD-valid only (`Fa3BuilderTests`) |
| C3 | Offline24 / outage / emergency deadlines re-verified against current MF publications on release day | ⛔ | rules in `src/Domain` cite sources; re-verification required |
| C4 | ERP vendor connector (e.g. Optima) verified against licensed vendor documentation, or remains disabled | ⛔ disabled | only neutral manifest format supported |
| C5 | Payment provider sandbox end-to-end (signed webhooks, duplicates, cancellations) | ⛔ not authorized | DEMO provider only |
| C6 | Production sends remain off until per-company grant and `ReleaseAllowsProductionSends` approved by two people | ✅ default off | `ApiBillingTests`, gateway options tests |

## D. Operations
| # | Gate | State | Evidence / owner |
|---|---|---|---|
| D1 | Terraform plan reviewed in the target account (no apply from developer machines) | 🟡 validate + 6 tests pass, never planned against AWS | `infra/aws` |
| D2 | Backup and restore drill on the target platform (RDS snapshot + PITR, S3 versioning) | 🟡 logical restore drilled locally | `docs/operations/drills/2026-12-restore-drill.md` |
| D3 | Dashboards and alerts live (API 5xx, latency, job backlog/dead letters, gateway errors, DB CPU/storage) | 🟡 defined in IaC, backlog metric missing | `infra/aws/monitoring.tf`, `docs/operations/observability.md` |
| D4 | Incident response roles, paging and status page | 🟡 process documented | `docs/operations/incident-response.md` |
| D5 | Performance targets met on production-like hardware (10k neutral import < 5 min; p95 list < 500 ms at 100k, 20 users) | 🟡 met locally | `docs/perf/benchmark-report.md` |
| D6 | Cost model reviewed against budget alarm | 🟡 | `docs/perf/cost-model.md`, `infra/aws/budget.tf` |
| D7 | Rollback plan for the release (previous image digests + roll-forward migration policy) | 🟡 documented | `docs/operations/runbooks.md` §3 |

## E. Approvals (names and dates recorded at release)
| Role | Scope | Signed |
|---|---|---|
| Engineering lead | A, D | — |
| Security reviewer (independent) | B | — |
| Qualified accountant / tax adviser | C2, C3 | — |
| Data protection officer / counsel | B7, B8 | — |
| Product owner | scope, pricing hypotheses, release notes | — |

Release proceeds only when every row is ✅ or carries a signed, time-boxed exception.
