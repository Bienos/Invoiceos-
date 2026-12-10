# ADR 0005: Envelope encryption of stored objects with per-tenant keys under a platform master key

Status: Accepted (recorded retroactively from code, 2026-12-09). The production KMS provider is **not implemented**.

## Context
Original documents, bank files, invoices and exports must be stored privately and encrypted with scoped keys (DROP-ONE). The database
must never hold an unwrapped key. KMS must be usable in AWS.

## Decision (as implemented in `src/Infrastructure/Storage/Crypto.cs`, `ObjectStorage.cs`)
- Port `IMasterKeyProvider` (`WrapAsync`, `UnwrapAsync`, `MasterKeyRef`, `IsProductionGrade`) in `src/Application/Common/Ports.cs`.
- Per tenant: a random 256-bit data key created at office creation, wrapped by the master key with context
  `invoiceos-tenant-key|{tenant}`, stored in `app.tenant_keys` (one `ACTIVE` per tenant, enforced by a unique partial index). It is
  unwrapped on demand and cached in memory for 5 minutes per tenant (`TenantKeyRing`).
- Per object: key = HKDF-SHA256(tenant key, salt `invoiceos-object-v1`, info `tenant|company|object`). Content is encrypted as
  64 KiB chunks with AES-256-GCM. Nonce = chunk counter. AAD = binding + chunk index + final flag (format `IOS1`, `ObjectCipher`). The
  plaintext SHA-256 is stored in `app.objects.sha256`.
- Blob key layout `t/{tenant}/c/{company}/{id}` (comment in `0001_foundation.sql`). Bytes go through `IBlobStore`.
- ASP.NET Data Protection keys use the same master key (ADR 0003).
- KSeF credentials use **separate** gateway-held sealing keys (`SealingKeyRing`, AES-256-GCM bound to tenant/company/connection/purpose).
  They are never encrypted by the API.
- Production guard: the API refuses to start in `Production` unless `IsProductionGrade` (`src/Api/Program.cs`).

## Evidence
`tests/IntegrationTests/Database/StorageTests.cs` (roundtrip of a large object, no plaintext at rest, other tenant cannot resolve or
decrypt, swap and bit-flip detected, company out of scope cannot store), `KeyRingEncryptionTests`, `GatewayCoreTests` (sealing binding
and rotation).

## Consequences and open items
- Update 2026-12-10: `AwsKmsMasterKeyProvider` exists (G-1). `MasterKeyRing` keeps retired master keys decrypt-only and the worker
  re-wraps tenant data keys onto the current key; tenant data keys rotate via the API (migration 0027, runbooks §5.2/§5.3).
- The worker lacks the production-grade check that the API has.
- `ObjectCipher` composes standard primitives with a custom framing format. It needs independent cryptographic review before release.
- Crypto-shredding (status `DESTROYED`) is honoured on read but not implemented as an operation.
- Only `FileSystemBlobStore` exists. The S3 adapter and blob deletion are missing.
