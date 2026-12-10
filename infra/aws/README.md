# InvoiceOS — AWS EU reference infrastructure (Terraform)

> **Nothing in this directory has been applied.** No `terraform plan` or `apply` was run against AWS, no AWS credentials were
> used, and no account, domain, certificate or secret exists for it. It was checked only offline: `fmt`, `init -backend=false`,
> `validate`, `terraform test` with a mocked provider, and a Trivy misconfiguration scan (results below). Applying it is a
> release decision taken outside the coding environment, in a separate cloud account, through the protected release workflow.

One environment root module (this directory) plus two small local modules:

| Path | Purpose |
|------|---------|
| `versions.tf`, `providers.tf` | Terraform >= 1.10, `hashicorp/aws ~> 6.75` (locked at 6.75.0 in `.terraform.lock.hcl` for linux/darwin/windows), partial S3 backend with `use_lockfile`, `allowed_account_ids`, default tags |
| `variables.tf` | All inputs, with validations (EU-only region, account id format, TLS policy, live-mutation gates) |
| `modules/network` | VPC, public/private/isolated subnets per AZ, NAT, VPC endpoints, flow logs |
| `modules/fargate_service` | One process: task definition, own task role, own execution role, own log group, optional ECS service |
| `kms.tf`, `secrets.tf` | CMKs per purpose, Secrets Manager containers (no values) |
| `rds.tf`, `storage.tf` | PostgreSQL 17, S3 object bucket (SSE-KMS, versioned), ECR |
| `ecs.tf`, `security_groups.tf` | Cluster, service discovery, the six task definitions, per-process security groups |
| `alb.tf`, `waf.tf` | Public ALB (HTTPS), access-log bucket, WAF |
| `monitoring.tf`, `budget.tf` | Alarms, task-crash events, SNS, monthly budget |
| `tests/safety_gates.tftest.hcl` | Offline tests of the safety defaults and gates (mocked provider) |
| `terraform.tfvars.example` | Placeholder values only |

## Architecture

```
                 Internet
                    │ 443 (80 → 301 to 443)
          ┌─────────▼──────────┐  WAF: rate limit/IP, IP reputation, common rules, known bad inputs
 public   │  ALB (TLS 1.2+)    │  access logs → S3 (SSE-S3)
 subnets  └─────────┬──────────┘  NAT gateways (one per AZ, or one with single_nat_gateway)
                    │ 8080
 private  ┌─────────▼──────────┐ 8080 ┌───────────────┐ 443 via NAT ┌──────────────────────────┐
 subnets  │ api (SPA + BFF)    ├─────▶│ gateway-read  ├────────────▶│ KSeF API (MF TEST / PROD) │
          │ OIDC via NAT :443  │  ┌──▶│ (Cloud Map)   │             └──────────────────────────┘
          └──┬──────────┬──────┘  │   └───────┬───────┘                        ▲
             │          │ 8080    │           │          ┌───────────────┐     │ 443 via NAT
             │          └─────────┼───────────┼─────────▶│ gateway-write ├─────┘
          ┌──┴───────┐            │           │     ┌───▶│ (Cloud Map)   │
          │ worker   ├────────────┘           │     │    └───────┬───────┘
          │ no inet  ├──────────────────────────────┘            │
          └──┬───┬───┘                        │                  │
             │   │ 443 via S3 gateway endpoint → objects bucket  │
 isolated ┌──▼───▼──────────────────────────────▼──────────────────▼──┐
 subnets  │ RDS PostgreSQL 17 (5432, TLS forced)                     │  no internet route
          └──────────────────────────────────────────────────────────┘
 All tasks → VPC endpoints (ECR api/dkr, Logs, Secrets Manager, KMS) and the S3 gateway endpoint (ECR layers; objects bucket for
 api and worker); flow logs on.
```

### What each process may reach (security groups + IAM)

| Process | Inbound | Outbound | Runtime IAM (task role) | Secrets (execution role, injected at start) |
|---------|---------|----------|-------------------------|---------------------------------------------|
| ALB | 443, 80 from `alb_ingress_cidrs` | api:8080 | — | — |
| api | ALB only | RDS, gateway-read, gateway-write, VPC endpoints (incl. S3), **internet 443 via NAT (OIDC provider)** | objects bucket Get/Put + List on `objects/`; `data` CMK via S3 only; `app` CMK encrypt/decrypt with encryption context | `db/app`, `auth/oidc-client-secret`, `gateway/read-hmac`, `gateway/write-hmac` (+ `platform/demo-payment-secret` only with `enable_demo_payments`) |
| worker | none | RDS, gateway-read, gateway-write, VPC endpoints (incl. S3) — **no internet** | same as api, plus DeleteObject on `objects/` (erasure, export expiry, re-encryption) and write-once audit anchors | `db/worker`, both gateway HMAC secrets (+ demo payment secret if enabled) |
| gateway-read | api, worker | RDS, VPC endpoints, **internet 443 via NAT (KSeF)** | none | `db/gw-read`, `gateway/read-hmac`, `gateway/read-credential-key`, `db/sim` (only if DEMO allowed) |
| gateway-write | api, worker | RDS, VPC endpoints, **internet 443 via NAT (KSeF)** | none | `db/gw-write`, `gateway/write-hmac`, `gateway/write-credential-key`, `db/sim` (only if DEMO allowed) |
| migrator-migrate | none | RDS, VPC endpoints | none | `db/owner` |
| migrator-bootstrap | none | RDS, VPC endpoints | none | RDS-managed master secret (`password` key → `PGPASSWORD`), `password` key of every `db/*` role |
| RDS | api, worker, both gateways, migrator on 5432 | — | — | — |
| S3 objects bucket | api, worker via the gateway endpoint | — | bucket policy: TLS only, PutObject only with SSE-KMS under the `data` CMK; public access blocked; IAM grants only api/worker on `objects/` | — |

This mirrors `infra/local/compose.yaml`: one image and one database role per process, separate read/write gateways with separate
HMAC secrets, sealing keys, database roles, task roles, execution roles and security groups. The read gateway can never read a
write-gateway secret (asserted in `tests/`). ECS Exec is disabled on every service (no interactive shell into financial-data processes).
Every task runs with a read-only root filesystem, all Linux capabilities dropped, a writable `/tmp` on task ephemeral storage and no public IP.

Gateway traffic inside the VPC is plain HTTP on 8080 (as in compose); each request is HMAC-signed by the caller and re-authorized by the
gateway against the database. ALB → api is also HTTP inside the VPC. End-to-end TLS (ECS Service Connect TLS or ALB → task HTTPS) is
a documented follow-up, not implemented.

### Egress (KSeF, OIDC)

Security groups cannot filter by host name, so api and both gateways may open HTTPS to any address via NAT. A production deployment
**must** add an egress allowlist; this module does not deploy one (cost and the need for a per-environment host list). Recommended:
AWS Network Firewall (stateful domain list, TLS SNI) in a dedicated firewall subnet, or a forward proxy, with:

| Process | Allowed hosts | Source |
|---------|---------------|--------|
| gateway-read, gateway-write | `api-test.ksef.mf.gov.pl` (TEST), `api.ksef.mf.gov.pl` (PROD, only with `ksef_production_enabled`) | `KSeF.Client/DI/KsefEnviromentsUris.cs` in the pinned `vendor/ksef-client-csharp` submodule (KSeF.Client 2.11.0) — the only base URLs `SdkKsefAdapter` uses |
| api | host of `oidc_authority` (discovery, token, JWKS endpoints) | deployment-specific |
| worker, migrator | none | — |

Whether MF requires source-IP registration for KSeF API access was not verified; `nat_egress_ips` is an output in case it does.

## Production safety gates (all default to OFF)

| Setting (task definition) | Variable | Default | Opt-in requirement (validated) |
|---------------------------|----------|---------|--------------------------------|
| `Gateway__AllowedEnvironments__*` (read / write) | `ksef_read_allowed_environments`, `ksef_write_allowed_environments` | `["DEMO"]` | `PROD` only with `ksef_production_enabled = true` |
| (deployment may talk to MF PROD at all) | `ksef_production_enabled` | `false` | only with `aspnetcore_environment = "Production"` |
| `Gateway__ReleaseAllowsProductionSends` (write gateway only) | `release_allows_production_sends` | `false` | requires `ksef_production_enabled` and `PROD` in the write list |
| `Platform__DemoPaymentSecret` (DEMO payment provider; no live provider exists) | `enable_demo_payments` | `false` | refused when `aspnetcore_environment = "Production"` |
| `Auth__SecureCookies`, `Auth__RequireMfa`, `Auth__RequireHttpsMetadata` | — | `true` (fixed) | not configurable here |
| `Http__ExposeOpenApi` | — | `false` (fixed) | — |

Company-level production grants in the application are still required in addition to the release gate.

## Secrets

Terraform creates only the Secrets Manager **containers** (name, description, CMK `secrets`); it never writes a value, so no secret
appears in plan output or state. The RDS master password is generated and rotated by RDS (`manage_master_user_password`) in its own
secret, also under the `secrets` CMK. Provisioning, done by an operator with a break-glass role in the target account (never from the
coding environment, CI or a chat/AI tool):

1. `terraform apply` creates the empty containers (`secret_arns` output).
2. Generate values locally on a trusted machine, e.g. `openssl rand -base64 32` for 256-bit keys (master key, credential sealing keys)
   and `openssl rand -base64 48` for HMAC secrets and role passwords.
3. `aws secretsmanager put-secret-value --secret-id <arn> --secret-string file://value` — for `db/<role>` a JSON document
   `{"password": "...", "connection_string": "Host=<rds_endpoint>;Port=5432;Database=invoiceos;Username=<role>;Password=<same password>;SSL Mode=Require"}`.
   The `password` key feeds `bootstrap-roles`, the `connection_string` key feeds the runtime process; both must match.
4. Shred the local files. Rotation = new value, re-run `bootstrap-roles` for database roles, then force a new deployment of the affected
   services (ECS reads secrets only at task start). Gateway sealing keys rotate by adding a new key reference (old keys stay for decryption):
   the module currently injects one key per gateway, so multi-key rotation requires adding the old key as a further secret (follow-up).

| Secret | Setting | Used by |
|--------|---------|---------|
| `db/owner`, `db/app`, `db/worker`, `db/gw-read`, `db/gw-write`, `db/sim` | `Database__Owner/App/Worker`, `Gateway__Database`, `Gateway__SimulatorDatabase`, `Bootstrap__Passwords__*` | migrator, api, worker, gateways |
| `auth/oidc-client-secret` | `Auth__ClientSecret` | api |
| `platform/demo-payment-secret` (only if enabled) | `Platform__DemoPaymentSecret` | api, worker |
| `gateway/read-hmac` | `Gateways__ReadSecret` = `Gateway__HmacSecret` | api, worker, gateway-read |
| `gateway/write-hmac` | `Gateways__WriteSecret` = `Gateway__HmacSecret` | api, worker, gateway-write |
| `gateway/read-credential-key` | `Gateway__CredentialKeys__<gateway_read_credential_key_ref>` | gateway-read |
| `gateway/write-credential-key` | `Gateway__CredentialKeys__<gateway_write_credential_key_ref>` | gateway-write |

`SSL Mode=Require` encrypts the connection (the server rejects plaintext: `rds.force_ssl=1`) but does not verify the server certificate,
because the runtime image does not contain the RDS CA bundle. Adding the bundle to the image and switching to `SSL Mode=VerifyFull`
is a follow-up.

## Release pipeline: migrations

The migrator is not a service. The release pipeline (separate, protected workflow with its own deploy role) does, in order:

1. Build images from one commit, scan them, push to ECR with tag = commit SHA (`release_image_tag`); tags are immutable.
2. `terraform apply` with the new `release_image_tag` (new task definition revisions; services keep running the old revision only until rollout).
   To migrate before services roll, apply with `-target=module.svc["migrator-migrate"]` first, or register the migrator task definition
   revision in the pipeline.
3. First deployment of an environment and after any database-role password rotation:
   `aws ecs run-task --cluster <ecs_cluster_name> --launch-type FARGATE --task-definition <migrator_task_definitions.bootstrap_roles> --network-configuration 'awsvpcConfiguration={subnets=[...],securityGroups=[...],assignPublicIp=DISABLED}'`
   (values from the `migrator_network` output). The admin connection string carries no password; Npgsql reads `PGPASSWORD`, which ECS
   injects from the RDS-managed master secret (the `PGPASSWORD` string is present in the Npgsql 10.0.4 assembly; not runtime-tested on AWS).
4. Every release: run `<migrator_task_definitions.migrate>` the same way, wait for `STOPPED`, require exit code 0
   (`aws ecs describe-tasks ... containers[0].exitCode`). Migrations are embedded, checksummed and idempotent; a modified migration is refused.
5. Roll services (`terraform apply` of the full stack, or `aws ecs update-service --force-new-deployment`). The deployment circuit breaker
   rolls back a revision whose tasks fail to become healthy. Migrations must be backward compatible with the previous release (expand/contract);
   rollback of a release is a new forward release, never a down-migration.

## Data protection and recovery

- RDS: CMK `rds` (storage, snapshots, Performance Insights), isolated subnets, not publicly accessible, Multi-AZ (`db_multi_az`, default
  true), deletion protection, final snapshot, `prevent_destroy`, PITR with `db_backup_retention_days` (default 35, the RDS maximum),
  automated backups retained after deletion, IAM authentication enabled, TLS 1.2 minimum.
- Logging: `log_statement=none`, `log_min_duration_statement=-1`, `log_min_error_statement=panic`, `log_parameter_max_length=0`,
  `log_parameter_max_length_on_error=0`: no SQL text and no bind parameters in logs (statements may carry financial data, NIPs, and
  `bootstrap-roles` sets passwords with `ALTER ROLE`). Connections, disconnections, lock waits and temp files are logged. Slow-query analysis
  uses Performance Insights (normalized SQL).
- Objects: S3 bucket (`S3BlobStore`, `Platform__BlobBucket`/`BlobPrefix=objects`/`BlobKmsKeyId`): SSE-KMS with CMK `data` and a bucket
  key, versioned, public access blocked, bucket-owner-enforced, TLS-only, `prevent_destroy`; writes use If-None-Match so an existing key
  is never overwritten. Objects are additionally envelope-encrypted by the application. Infrastructure never expires current objects;
  retention and erasure are application decisions. A deleted object stays recoverable as a noncurrent version for
  `object_store_noncurrent_version_days` (default 35, then expired); this is also how long erased ciphertext lingers. Restore drills (RDS
  PITR to a new instance, restoring a noncurrent object version) are part of the runbooks and were not executed.

## Monitoring

Alarms (SNS topic from `alarm_sns_topic_arn`, or a KMS-encrypted topic created here):
ALB-generated 5xx, API 5xx, API p95 latency > `alarm_latency_p95_seconds` (default 0.5 s) for 5 minutes, unhealthy API targets,
RDS CPU / free storage / connections, running-task deficit per service (Container Insights), and an EventBridge rule that reports every task
stopped with `EssentialContainerExited` or `TaskFailedToStart` (crash / restart loop). Budget: monthly `monthly_budget_usd`, 80 % actual and
100 % forecast notifications.

Monitoring gaps (not faked):
- Job backlog and worker liveness are covered (log metric filters on the worker's JSON `JobBacklog` line, alarms `job-backlog-age` and
  `job-dead`, worker heartbeat health check; see runbooks §6). Metrics are per deployment, not per kind or tenant.
- Gateways: container health check `dotnet InvoiceOS.Ksef*Gateway.dll --healthcheck` probes `/health/live` over loopback (the image
  has no curl/wget). Liveness only: a database outage shows in `/health/ready` and must not replace the task.
- If an external SNS topic is supplied, its policy must allow `cloudwatch.amazonaws.com`, `events.amazonaws.com` and
  `budgets.amazonaws.com` to publish (and its CMK to be used by them).
- The budget filters on the `Stack` tag, which must be activated as a cost-allocation tag in the payer account
  (`activate_cost_allocation_tags = true` there, or the Billing console).

## Blockers and limitations (application side)

1. **Master key = KMS.** api and worker get `Platform__KmsKeyId` (the `app` CMK); `AwsKmsMasterKeyProvider` wraps tenant data keys with
   KMS Encrypt/Decrypt bound to the encryption context key `invoiceos:context`, which the task-role policy requires. The provider is tested
   against an in-memory KMS stand-in only; it has **not** been exercised against AWS KMS. There is no re-wrap tool yet: data wrapped by a
   local key (e.g. a staging database restored into production) cannot be unwrapped by the KMS provider.
2. **S3 object store tested against LocalStack only.** `S3BlobStore` (write-once via If-None-Match, SHA-256 checksums, SSE-KMS header,
   404 → not found) passes its integration tests against LocalStack 4.0; it has not run against AWS S3, and the bucket policy's SSE
   conditions have not been exercised by AWS. There is no migration from a filesystem store: this reference has never been deployed.
3. Gateway credential-key rotation needs more than one injected key (see Secrets).
4. Database server certificate is not verified (see Secrets).

## Accepted scan findings

`trivy config infra/aws` (Trivy 0.77.0) reports **0** findings with the inline exceptions below; without them it reports exactly these three
(scan of a copy with the `#trivy:ignore` lines removed):

| ID | Severity | Resource | Why it is accepted |
|----|----------|----------|--------------------|
| AWS-0053 (`aws-elb-alb-not-public`) | HIGH | `aws_lb.this` | The SPA/BFF is an internet application by design. Mitigations: WAF, HTTPS-only with TLS 1.2+, HTTP only redirects, `drop_invalid_header_fields`, strictest desync mitigation, only the API is a target. Narrow `alb_ingress_cidrs` for private deployments. |
| AWS-0132 (`aws-s3-encryption-customer-key`) | HIGH | `aws_s3_bucket_server_side_encryption_configuration.alb_logs` | ALB access-log delivery supports only SSE-S3 (AES256); an SSE-KMS bucket does not receive logs. The bucket holds access logs only (no financial payloads), is private, versioned, TLS-only and expires objects. |
| AWS-0089 (`aws-s3-enable-logging`) | LOW | `aws_s3_bucket.alb_logs` | The bucket is itself the log sink; logging it into another bucket adds a bucket with the same issue. Use CloudTrail S3 data events if access auditing is required. |

The `#trivy:ignore:AVD-AWS-0104` comment on `aws_vpc_security_group_egress_rule.internet_https` documents the deliberate 0.0.0.0/0:443 egress
(see Egress); Trivy 0.77.0 does not evaluate that resource type, so the comment currently suppresses nothing.

## Verification performed (offline)

Run in `infra/aws` with AWS credentials removed from the environment (`env -u AWS_ACCESS_KEY_ID -u AWS_SECRET_ACCESS_KEY ...`):

```
terraform version                                  # Terraform v1.17.3 on linux_amd64 (official zip, SHA256SUMS verified)
terraform fmt -check -recursive                    # exit 0
terraform init -backend=false -input=false -lockfile=readonly   # Installed hashicorp/aws v6.75.0 (signed by HashiCorp)
terraform validate                                 # Success! The configuration is valid.
terraform test                                     # Success! 7 passed, 0 failed.   (mocked AWS provider)
trivy config infra/aws                             # Trivy 0.77.0 (release tarball, checksum verified): 0 misconfigurations; 104 checks passed
```

The tests were mutation-checked: forcing `Gateway__ReleaseAllowsProductionSends="true"` or giving the worker internet egress makes
`defaults_are_safe` fail. CI (`.github/workflows/ci.yml`, job `terraform`) repeats fmt/init/validate/test; the repository-wide Trivy
filesystem scan in the `security` job covers this directory.

Not verified: `terraform plan`/`apply` against AWS, AWS-side acceptance of every argument (e.g. parameter values, WAF rule names, Container
Insights metric availability), service behaviour on Fargate (S3 access through the gateway endpoint, secrets injection, `PGPASSWORD`), restore drills, and real costs.

## Estimated monthly cost (eu-central-1, on-demand, USD)

Unit prices were read on 2026-12-09 from the AWS Price List bulk API
(`https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/<service>/current/eu-central-1/index.json`, publication dates 2026-11-25 to
2026-12-08). Usage figures are **assumptions** for a small production tenant base; taxes, support plans, data transfer out to the internet,
Savings Plans/Reserved Instances and free tiers are not included. 730 hours/month.

| Component | Assumption | Unit price (verified) | ≈ USD/month |
|-----------|------------|-----------------------|------------:|
| Fargate api | 2 tasks × 1 vCPU / 2 GB, x86 | $0.04656 vCPU-h, $0.00511 GB-h | 82.90 |
| Fargate worker | 1 × 1 vCPU / 4 GB (measured peak 1.3–1.8 GB reconciling 200k documents, see `docs/perf`) | same | 48.91 |
| Fargate gateways | 2 × 0.5 vCPU / 1 GB | same | 41.45 |
| Fargate migrator | a few minutes per release | same | < 0.10 |
| RDS PostgreSQL | db.m7g.large Multi-AZ | $0.401 /h | 292.73 |
| RDS storage | 100 GB gp3 Multi-AZ | $0.274 GB-mo | 27.40 |
| RDS backup | 100 GB beyond the free allowance (35-day PITR) | $0.103 GB-mo | 10.30 |
| ALB | 1 ALB, avg 2 LCU | $0.027 /h, $0.008 LCU-h | 31.39 |
| WAF | 1 web ACL, 4 rules, 10 M requests | $5 ACL, $1 rule, $0.60 /M | 15.00 |
| NAT gateways | 2 (one per AZ), 50 GB processed | $0.052 /h, $0.052 GB | 78.52 |
| Public IPv4 | 2 NAT EIPs + 2 ALB addresses | $0.005 /h each | 14.60 |
| Interface VPC endpoints | 5 endpoints × 2 AZ, 50 GB | $0.012 /h, $0.01 GB | 88.10 |
| S3 objects | 50 GB Standard, 1 M PUT/LIST, 5 M GET (price list 2026-12-10) | $0.0245 GB-mo, $0.0054 /1k PUT, $0.0043 /10k GET | 8.78 |
| Secrets Manager | 14 secrets (13 + RDS master) | $0.40 /secret | 5.60 |
| KMS | 5 CMKs (rotation adds up to 2 billed versions per key over time) | $1 /key | 5.00 |
| ECR | 10 GB images | $0.10 GB-mo | 1.00 |
| CloudWatch Logs | 30 GB/month ingested; ~360 GB stored at 365-day retention | $0.63 GB ingest, $0.0324 GB-mo | 30.56 |
| CloudWatch alarms | 15 standard alarms | $0.10 /alarm | 1.50 |
| **Total (verified unit prices)** | | | **≈ 784** |

Unverified (not in the files read, add when sizing): Container Insights metrics and performance log events (rough estimate $10–20),
S3 noncurrent-version storage and SSE-KMS requests (bucket key enabled), RDS Enhanced Monitoring log ingestion, Performance Insights beyond the 7-day free retention, ALB access-log
S3 storage (cents), data transfer out. Optional egress firewall (AWS Network Firewall: one endpoint per AZ plus per-GB processing) is not
priced because it is not deployed. Biggest levers: `db_multi_az=false` for non-production (−$146 instance, −$13.70 storage),
`single_nat_gateway=true` (−$38 NAT, −$3.65 IPv4), `cpu_architecture="ARM64"` (Fargate ARM $0.03725 vCPU-h / $0.00409 GB-h, about −20 %).
