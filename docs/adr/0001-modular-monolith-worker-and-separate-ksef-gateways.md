# ADR 0001: Modular monolith, separate worker, and separate KSeF read/write gateways

Status: Accepted (recorded retroactively from code, 2026-12-09)

## Context
DROP-ONE asks for a modular monolith with a worker and separately scoped read/write KSeF gateways, and says to avoid speculative
distributed architecture. KSeF credentials and production sends are the most sensitive capabilities in the system.

## Decision (as implemented)
- One solution with layered projects: `src/Domain` (no IO), `src/Application` (ports, e.g. `IMasterKeyProvider`, `IBlobStore`,
  `IClassificationModel`), `src/Infrastructure` (Dapper/Npgsql, features, jobs, storage), and hosts:
  - `src/Api`: same-origin SPA host + BFF, DB role `invoiceos_app` (`DependencyInjection.AddInvoiceOsInfrastructure(…, DbRole.App)`).
  - `src/Worker`: background job runner and scheduler, DB role `invoiceos_worker`.
  - `src/KsefReadGateway` / `src/KsefWriteGateway`: thin hosts over `src/KsefGatewayCore` (`GatewayApp.Build(GatewayKind.Read|Write)`),
    each with its own DB role (`invoiceos_gw_read` / `invoiceos_gw_write`), HMAC secret, sealing keys and allowed environments.
  - `src/Migrator`: a one-shot deploy tool, never part of a runtime process.
- Each process receives **exactly one** runtime DB role. Only the gateways can read KSeF credential ciphertext
  (`app.gateway_get_credential`), and only the write gateway can pass `app.gateway_check_submission`.
- API/Worker call gateways over HTTP with HMAC (`src/Infrastructure/Gateways/GatewayClients.cs`, `KsefContracts.GatewayAuth`).
  Unconfigured gateways fail closed (`GATEWAY_NOT_CONFIGURED`).
- Contracts between hosts are in `src/KsefContracts`. The public API contract is `contracts/openapi.v1.json` (drift test
  `OpenApiContractTests`).

## Consequences
- A compromise of the API process does not yield KSeF credentials or the ability to send without a DB-recorded approved attempt.
- Blast radius of a compromised worker: all tenants' job execution (pooled design), but no credential access.
- Four deployable processes plus a migrator. No message broker: the DB is the queue (ADR 0004).
- The DEMO simulator runs inside the gateways with its own role `invoiceos_sim`, and serves only DEMO companies.
