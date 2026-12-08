# Build status — InvoiceOS Drop One

Last updated: 2026-12-08 (UTC). This file is the authoritative progress log across context windows.
Rule: only results actually observed are recorded here. "Not verified" means not verified.

## Toolchain (verified in this workspace)
- .NET SDK 10.0.404 (LTS line, `global.json` pins 10.0.x with rollForward latestFeature), installed at `/root/.dotnet`.
- Docker 27 (daemon started manually in the sandbox), images `postgres:17-alpine`, `quay.io/keycloak/keycloak:26.4`.
- Official MF KSeF C# client `CIRFMF/ksef-client-csharp` v2.11.0, git submodule `vendor/ksef-client-csharp` @ `d4d9dc43a0521e4af3f73f02215937b8159fd538`, compiled from source for net10.0 via `vendor/build/*` wrapper projects (the upstream NuGet feed is GitHub Packages and needs a PAT; building from pinned source avoids that blocker).
- Official FA(3) / UPO XSDs copied from `CIRFMF/ksef-docs` / SDK into `vendor/ksef-api-schemas/` (provenance in that folder's README/LICENSE).

## Work packages
| WP | Scope | State |
|----|-------|-------|
| WP1 | Solution skeleton, pinned deps, SDK build | done (this commit) |
| WP2 | Domain core + unit tests | done for current domain surface (92 tests green) |
| WP3 | SQL schema, roles, FORCE RLS, outbox/jobs/fencing, audit chain, encrypted storage, integration tests | next |
| WP4 | API/BFF (OIDC cookie + CSRF), authz, endpoints, OpenAPI | pending |
| WP5 | Worker, KSeF read/write gateways (SDK adapters + DEMO simulator) | pending |
| WP6 | React Polish UI | pending |
| WP7 | Compose stack, Keycloak MFA realm, seed, Playwright E2E, benchmarks | pending |
| WP8 | Terraform (no apply), CI, scans/SBOM, docs, acceptance matrix, release checklist | pending |

## Verified results (exact commands)
```
cd tests/UnitTests && dotnet build      # 0 errors
dotnet run --no-build                   # InvoiceOS.UnitTests Total: 92, Errors: 0, Failed: 0, Skipped: 0
```
Covered by these tests:
- FA(3) builder: generated XML for VAT 23%, multi-rate + zw, correction (KOR, by difference with StanPrzed) validates against the official `schemat_FA(3)_v1-0E.xsd` (offline, no network resolution); deterministic hash; official SDK sample validates.
- Reconciliation: all 6 cases of `fixtures/cases.json`; duplicate, ambiguous (missing ≠ zero), coverage-limited claims, declared/derived out-of-scope, composite fallback, cross-supplier number clash, determinism under shuffle, stable issue key vs evidence hash, tenant-scoped issue identity, unlinked correction, denominator.
- Import hardening: XXE/DTD/billion-laughs rejection, size cap, error messages do not echo content, FA(2) unsupported, ZIP bomb/traversal/entry-count, CSV formula neutralization, quoted CSV parsing and limits, ERP neutral manifest (hash/count/rejections/value maps/missing-not-zero), 100k-row streaming, invalid UTF-8.
- Bank: camt.053 booked entries only, unsupported format fails closed, partial/multi/one-to-many/refund/currency/overpayment, amount-only never proposed, token boundaries.
- Rules: validation against chart, balance, unknown fields, same-priority conflict, missing/inconsistent totals abstain, simulation diff + gold precision + deterministic report hash, automation policy defaults to review.
- Common: Polish calendar (Easter, Wigilia from 2025), MF offline24 example (2025-07-08 + failure 07-09..07-12 → 2025-07-22), emergency reset/total failure, NIP checksum + synthetic NIP prefix 99, Money currency safety, strict decimals, numbering series, recurring occurrence keys, submission state machine (no blind resend), HWM cursor continuation, backoff, AI output guard (strict JSON, chart-bound, injection, abstain), redaction, AI vs rule baseline, entitlements (read/export never blocked).

## Unavailable integrations / external blockers
- KSeF TEST/DEMO/PROD credentials (certificate/token, NIP context): not available; live KSeF calls not executed. Real adapters to be built on the official SDK; DEMO simulator used for workflow tests, labelled DEMO.
- Payment provider: no sandbox credentials authorised; hosted-payment adapter will be built against the documented webhook signature scheme and tested with synthetic signed payloads only.
- ERP vendor formats (Optima, Symfonia, enova, Rewizor…): no licensed specs; only the neutral `invoiceos.erp-neutral/1` manifest format is supported, vendor formats fail closed.
- Tax treatments / rule templates: require qualified accountant approval before use with real data.

## Next work
WP3: migrations (`db/migrations/*.sql`), owner/migrator/app/worker/gateway roles, FORCE RLS with transaction-local `app.tenant_id`, jobs-as-outbox with lease + fencing, append-only hash-chained audit, envelope-encrypted object storage, Testcontainers integration tests (cross-tenant, revocation, fencing).
