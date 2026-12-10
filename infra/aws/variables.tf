# All values are placeholders until an operator supplies them (see terraform.tfvars.example). No real account id, domain, ARN or secret
# belongs in this repository.

# ---------------------------------------------------------------------------------------------------------------------
# Account, region, naming
# ---------------------------------------------------------------------------------------------------------------------
variable "aws_account_id" {
  description = "Target AWS account id. The provider refuses to run against any other account (allowed_account_ids)."
  type        = string
  validation {
    condition     = can(regex("^[0-9]{12}$", var.aws_account_id))
    error_message = "aws_account_id must be a 12-digit AWS account id."
  }
}

variable "region" {
  description = "AWS region. EU data residency: only eu-* regions are accepted."
  type        = string
  default     = "eu-central-1"
  validation {
    condition     = startswith(var.region, "eu-")
    error_message = "InvoiceOS financial data must stay in the EU: region must start with \"eu-\"."
  }
}

variable "project" {
  description = "Project name used in resource names and tags."
  type        = string
  default     = "invoiceos"
  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{1,11}$", var.project))
    error_message = "project must be 2-12 lowercase letters, digits or hyphens (ALB/target group names are limited to 32 characters)."
  }
}

variable "environment" {
  description = "Environment name (for example prod, staging). Used in names and tags."
  type        = string
  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{1,11}$", var.environment))
    error_message = "environment must be 2-12 lowercase letters, digits or hyphens."
  }
}

variable "owner_tag" {
  description = "Owning team (tag Owner)."
  type        = string
  default     = "platform"
}

variable "cost_center_tag" {
  description = "Cost centre (tag CostCenter, used as a cost-allocation tag)."
  type        = string
  default     = "invoiceos"
}

variable "activate_cost_allocation_tags" {
  description = "Activate Project/Environment/CostCenter/Service as cost-allocation tags. Only works in the payer (management) account."
  type        = bool
  default     = false
}

# ---------------------------------------------------------------------------------------------------------------------
# Network
# ---------------------------------------------------------------------------------------------------------------------
variable "vpc_cidr" {
  description = "VPC CIDR. Split into public (ALB only), private (ECS tasks) and isolated (RDS) subnets per AZ."
  type        = string
  default     = "10.40.0.0/16"
  validation {
    condition     = can(cidrnetmask(var.vpc_cidr)) && tonumber(split("/", var.vpc_cidr)[1]) <= 20
    error_message = "vpc_cidr must be a valid IPv4 CIDR of /20 or larger."
  }
}

variable "az_count" {
  description = "Number of availability zones (2 or 3)."
  type        = number
  default     = 2
  validation {
    condition     = var.az_count >= 2 && var.az_count <= 3
    error_message = "az_count must be 2 or 3."
  }
}

variable "single_nat_gateway" {
  description = "Use one NAT gateway instead of one per AZ (cheaper, but KSeF/OIDC egress then depends on a single AZ)."
  type        = bool
  default     = false
}

# ---------------------------------------------------------------------------------------------------------------------
# Edge: ALB + WAF
# ---------------------------------------------------------------------------------------------------------------------
variable "public_hostname" {
  description = "Public host name of the SPA/BFF (for example app.example.com). DNS is managed outside this module."
  type        = string
  validation {
    condition     = can(regex("^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$", var.public_hostname))
    error_message = "public_hostname must be a lowercase DNS name without scheme or path."
  }
}

variable "acm_certificate_arn" {
  description = "ARN of an issued ACM certificate for public_hostname, in the same region."
  type        = string
  validation {
    condition     = can(regex("^arn:aws:acm:eu-[a-z]+-[0-9]:[0-9]{12}:certificate/[0-9a-f-]{36}$", var.acm_certificate_arn))
    error_message = "acm_certificate_arn must be an ACM certificate ARN in an eu-* region."
  }
}

variable "alb_ingress_cidrs" {
  description = "CIDRs allowed to reach the ALB on 443/80. Public internet by default (end-user SPA); narrow for private deployments."
  type        = list(string)
  default     = ["0.0.0.0/0"]
  validation {
    condition     = length(var.alb_ingress_cidrs) > 0 && alltrue([for c in var.alb_ingress_cidrs : can(cidrnetmask(c))])
    error_message = "alb_ingress_cidrs must contain valid IPv4 CIDRs."
  }
}

variable "alb_ssl_policy" {
  description = "ALB TLS policy. Default allows TLS 1.3 and 1.2 only."
  type        = string
  default     = "ELBSecurityPolicy-TLS13-1-2-2021-06"
  validation {
    condition     = contains(["ELBSecurityPolicy-TLS13-1-2-2021-06", "ELBSecurityPolicy-TLS13-1-2-Res-2021-06", "ELBSecurityPolicy-TLS13-1-3-2021-06"], var.alb_ssl_policy)
    error_message = "alb_ssl_policy must be a TLS 1.2+ (TLS13-1-2*) or TLS 1.3-only policy."
  }
}

variable "waf_rate_limit_per_5min" {
  description = "WAF rate-based rule: maximum requests per client IP per 5 minutes before blocking."
  type        = number
  default     = 1000
  validation {
    condition     = var.waf_rate_limit_per_5min >= 100
    error_message = "waf_rate_limit_per_5min must be >= 100 (AWS minimum is 10; keep headroom for SPA asset loads)."
  }
}

# ---------------------------------------------------------------------------------------------------------------------
# Application
# ---------------------------------------------------------------------------------------------------------------------
variable "release_image_tag" {
  description = "Immutable image tag (for example the git commit SHA) deployed for every service. ECR tags are immutable."
  type        = string
  validation {
    condition     = can(regex("^[A-Za-z0-9][A-Za-z0-9._-]{6,127}$", var.release_image_tag)) && !contains(["latest", "main", "master"], var.release_image_tag)
    error_message = "release_image_tag must be an immutable release identifier (7-128 chars), never latest/main/master."
  }
}

variable "cpu_architecture" {
  description = "Fargate CPU architecture; images must be built for it (deploy/Dockerfile supports amd64 and arm64)."
  type        = string
  default     = "X86_64"
  validation {
    condition     = contains(["X86_64", "ARM64"], var.cpu_architecture)
    error_message = "cpu_architecture must be X86_64 or ARM64."
  }
}

variable "aspnetcore_environment" {
  description = "ASPNETCORE_ENVIRONMENT / DOTNET_ENVIRONMENT for all processes. Production refuses non-KMS master key material (see README: blocker)."
  type        = string
  default     = "Production"
  validation {
    condition     = contains(["Production", "Staging"], var.aspnetcore_environment)
    error_message = "aspnetcore_environment must be Production or Staging (Development/Testing are local-only)."
  }
}

variable "oidc_authority" {
  description = "Managed OIDC provider authority (issuer) URL, https only."
  type        = string
  validation {
    condition     = can(regex("^https://[^\\s/]+(/[^\\s]*)?$", var.oidc_authority))
    error_message = "oidc_authority must be an https URL."
  }
}

variable "oidc_client_id" {
  description = "OIDC client id of the BFF (confidential client; the secret lives in Secrets Manager)."
  type        = string
  validation {
    condition     = length(var.oidc_client_id) > 0
    error_message = "oidc_client_id must not be empty."
  }
}

variable "gateway_read_credential_key_ref" {
  description = "Active credential sealing key reference of the read gateway (Gateway__ActiveCredentialKeyRef)."
  type        = string
  default     = "r1"
  validation {
    condition     = can(regex("^[a-z0-9-]{1,32}$", var.gateway_read_credential_key_ref))
    error_message = "Key references are 1-32 lowercase letters, digits or hyphens."
  }
}

variable "gateway_write_credential_key_ref" {
  description = "Active credential sealing key reference of the write gateway (Gateway__ActiveCredentialKeyRef)."
  type        = string
  default     = "w1"
  validation {
    condition     = can(regex("^[a-z0-9-]{1,32}$", var.gateway_write_credential_key_ref))
    error_message = "Key references are 1-32 lowercase letters, digits or hyphens."
  }
}

variable "services" {
  description = "Per-service Fargate sizing and desired count. Gateways run 1 task by default (send ledger/idempotency make >1 safe, but egress allowlists are simpler)."
  type = map(object({
    cpu           = number
    memory        = number
    desired_count = number
  }))
  default = {
    api           = { cpu = 1024, memory = 2048, desired_count = 2 }
    worker        = { cpu = 1024, memory = 4096, desired_count = 1 }
    gateway-read  = { cpu = 512, memory = 1024, desired_count = 1 }
    gateway-write = { cpu = 512, memory = 1024, desired_count = 1 }
  }
  validation {
    condition     = alltrue([for k in ["api", "worker", "gateway-read", "gateway-write"] : contains(keys(var.services), k)])
    error_message = "services must define api, worker, gateway-read and gateway-write."
  }
}

# ---------------------------------------------------------------------------------------------------------------------
# Live-mutation gates. Everything that can change state outside InvoiceOS is OFF unless explicitly opted in.
# ---------------------------------------------------------------------------------------------------------------------
variable "ksef_read_allowed_environments" {
  description = "Gateway__AllowedEnvironments of the read gateway. DEMO = InvoiceOS simulator, TEST = MF test environment, PROD = MF production."
  type        = list(string)
  default     = ["DEMO"]
  validation {
    condition     = length(var.ksef_read_allowed_environments) > 0 && alltrue([for e in var.ksef_read_allowed_environments : contains(["DEMO", "TEST", "PROD"], e)])
    error_message = "Allowed values: DEMO, TEST, PROD (at least one)."
  }
  validation {
    condition     = !contains(var.ksef_read_allowed_environments, "PROD") || var.ksef_production_enabled
    error_message = "PROD requires ksef_production_enabled = true (explicit opt-in)."
  }
}

variable "ksef_write_allowed_environments" {
  description = "Gateway__AllowedEnvironments of the write gateway (credential registration, sessions, invoice sends)."
  type        = list(string)
  default     = ["DEMO"]
  validation {
    condition     = length(var.ksef_write_allowed_environments) > 0 && alltrue([for e in var.ksef_write_allowed_environments : contains(["DEMO", "TEST", "PROD"], e)])
    error_message = "Allowed values: DEMO, TEST, PROD (at least one)."
  }
  validation {
    condition     = !contains(var.ksef_write_allowed_environments, "PROD") || var.ksef_production_enabled
    error_message = "PROD requires ksef_production_enabled = true (explicit opt-in)."
  }
}

variable "ksef_production_enabled" {
  description = "Explicit opt-in that this deployment may talk to MF KSeF PRODUCTION at all. Default false."
  type        = bool
  default     = false
  validation {
    condition     = !var.ksef_production_enabled || var.aspnetcore_environment == "Production"
    error_message = "KSeF PROD may only be enabled in a Production environment."
  }
}

variable "release_allows_production_sends" {
  description = "Gateway__ReleaseAllowsProductionSends of the write gateway: release-level gate for sending invoices to KSeF PROD (each company also needs its own grant). Default false."
  type        = bool
  default     = false
  validation {
    condition     = !var.release_allows_production_sends || (var.ksef_production_enabled && contains(var.ksef_write_allowed_environments, "PROD"))
    error_message = "release_allows_production_sends requires ksef_production_enabled = true and PROD in ksef_write_allowed_environments."
  }
}

variable "enable_demo_payments" {
  description = "Configure the DEMO payment provider (synthetic webhooks, Platform__DemoPaymentSecret). There is no live payment provider in this build. Never in Production."
  type        = bool
  default     = false
  validation {
    condition     = !var.enable_demo_payments || var.aspnetcore_environment != "Production"
    error_message = "The DEMO payment provider must not be configured in a Production environment."
  }
}

# ---------------------------------------------------------------------------------------------------------------------
# Database (RDS PostgreSQL)
# ---------------------------------------------------------------------------------------------------------------------
variable "db_engine_version" {
  description = "RDS PostgreSQL engine version. Major 17 matches infra/local/compose.yaml (postgres:17-alpine) and CI."
  type        = string
  default     = "17"
  validation {
    condition     = can(regex("^17(\\.[0-9]+)?$", var.db_engine_version))
    error_message = "db_engine_version must be PostgreSQL 17.x (same major as local/CI); upgrade majors deliberately."
  }
}

variable "db_instance_class" {
  description = "RDS instance class."
  type        = string
  default     = "db.m7g.large"
}

variable "db_allocated_storage_gb" {
  description = "Initial gp3 storage (GB)."
  type        = number
  default     = 100
}

variable "db_max_allocated_storage_gb" {
  description = "Storage autoscaling ceiling (GB)."
  type        = number
  default     = 1000
}

variable "db_multi_az" {
  description = "Multi-AZ standby (synchronous replication, automatic failover)."
  type        = bool
  default     = true
}

variable "db_backup_retention_days" {
  description = "Automated backup / point-in-time recovery window in days (RDS maximum 35)."
  type        = number
  default     = 35
  validation {
    condition     = var.db_backup_retention_days >= 7 && var.db_backup_retention_days <= 35
    error_message = "db_backup_retention_days must be between 7 and 35."
  }
}

variable "db_deletion_protection" {
  description = "RDS deletion protection. Keep true outside disposable test environments."
  type        = bool
  default     = true
}

variable "db_performance_insights_retention_days" {
  description = "Performance Insights retention (7 = free tier, or a multiple of 31 up to 731)."
  type        = number
  default     = 7
}

# ---------------------------------------------------------------------------------------------------------------------
# Storage, logs, registry
# ---------------------------------------------------------------------------------------------------------------------
variable "audit_anchor_retention_days" {
  description = "COMPLIANCE-mode Object Lock retention of each audit anchor, in days. Irreversible per object; decide with legal counsel (no default)."
  type        = number
  validation {
    condition     = var.audit_anchor_retention_days >= 1 && var.audit_anchor_retention_days <= 36500 && floor(var.audit_anchor_retention_days) == var.audit_anchor_retention_days
    error_message = "audit_anchor_retention_days must be a whole number of days between 1 and 36500."
  }
}

variable "log_retention_days" {
  description = "CloudWatch Logs retention for application, flow, WAF and database logs."
  type        = number
  default     = 365
  validation {
    condition     = contains([1, 3, 5, 7, 14, 30, 60, 90, 120, 150, 180, 365, 400, 545, 731, 1096, 1827, 2192, 2557, 2922, 3288, 3653], var.log_retention_days)
    error_message = "log_retention_days must be a CloudWatch Logs retention value."
  }
}

variable "alb_access_log_retention_days" {
  description = "Days ALB access logs are kept in S3 before expiry."
  type        = number
  default     = 90
}

variable "object_store_ia_transition" {
  description = "EFS lifecycle: move encrypted objects not read for this period to Infrequent Access. Objects are never expired by infrastructure; retention/erasure is application-controlled."
  type        = string
  default     = "AFTER_30_DAYS"
  validation {
    condition     = contains(["AFTER_7_DAYS", "AFTER_14_DAYS", "AFTER_30_DAYS", "AFTER_60_DAYS", "AFTER_90_DAYS", "AFTER_180_DAYS", "AFTER_270_DAYS", "AFTER_365_DAYS"], var.object_store_ia_transition)
    error_message = "object_store_ia_transition must be an EFS transition_to_ia value."
  }
}

variable "ecr_keep_image_count" {
  description = "Number of release images kept per ECR repository."
  type        = number
  default     = 50
}

# ---------------------------------------------------------------------------------------------------------------------
# Monitoring and cost
# ---------------------------------------------------------------------------------------------------------------------
variable "alarm_sns_topic_arn" {
  description = "Existing SNS topic for alarms. null = create a KMS-encrypted topic in this stack (subscribe on-call to it out of band)."
  type        = string
  default     = null
  validation {
    condition     = var.alarm_sns_topic_arn == null || can(regex("^arn:aws:sns:eu-[a-z]+-[0-9]:[0-9]{12}:[A-Za-z0-9_-]+$", var.alarm_sns_topic_arn))
    error_message = "alarm_sns_topic_arn must be null or an SNS topic ARN in an eu-* region."
  }
}

variable "alarm_latency_p95_seconds" {
  description = "ALB target response time p95 alarm threshold (seconds)."
  type        = number
  default     = 0.5
}

variable "db_cpu_alarm_percent" {
  description = "RDS CPU alarm threshold (%)."
  type        = number
  default     = 80
}

variable "db_free_storage_alarm_bytes" {
  description = "RDS free storage alarm threshold (bytes)."
  type        = number
  default     = 10737418240 # 10 GiB
}

variable "db_connections_alarm_threshold" {
  description = "RDS DatabaseConnections alarm threshold. Size it to max_connections of the instance class (db.m7g.large ≈ 800+)."
  type        = number
  default     = 400
}

variable "monthly_budget_usd" {
  description = "Monthly cost budget (USD) for resources tagged with this project/environment."
  type        = number
  default     = 1500
  validation {
    condition     = var.monthly_budget_usd > 0
    error_message = "monthly_budget_usd must be positive."
  }
}

variable "budget_notification_emails" {
  description = "E-mail addresses for budget notifications (in addition to the alarm SNS topic)."
  type        = list(string)
  default     = []
}

variable "job_backlog_alarm_seconds" {
  description = "Alarm when the oldest runnable job has waited longer than this (seconds)."
  type        = number
  default     = 900
  validation {
    condition     = var.job_backlog_alarm_seconds >= 60
    error_message = "job_backlog_alarm_seconds must be at least 60."
  }
}
