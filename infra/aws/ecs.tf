# ECS Fargate: four long-running services (api, worker, gateway-read, gateway-write) and two one-off migrator task definitions
# (migrator-bootstrap = "bootstrap-roles", migrator-migrate = "migrate") that the release pipeline runs before a deploy.
# Each process: own task role, own execution role (reads only its own secrets), own security group, own log group.

resource "aws_ecs_cluster" "this" {
  name = local.name
  setting {
    name  = "containerInsights"
    value = "enabled"
  }
}

resource "aws_ecs_cluster_capacity_providers" "this" {
  cluster_name       = aws_ecs_cluster.this.name
  capacity_providers = ["FARGATE"]
  default_capacity_provider_strategy {
    capacity_provider = "FARGATE"
    weight            = 1
  }
}

resource "aws_service_discovery_private_dns_namespace" "this" {
  name        = "${local.name}.internal"
  description = "Private service discovery for InvoiceOS KSeF gateways"
  vpc         = module.network.vpc_id
}

resource "aws_service_discovery_service" "gateway" {
  for_each = toset(["gateway-read", "gateway-write"])
  name     = each.key
  dns_config {
    namespace_id   = aws_service_discovery_private_dns_namespace.this.id
    routing_policy = "MULTIVALUE"
    dns_records {
      type = "A"
      ttl  = 10
    }
  }
}

# ---------------------------------------------------------------------------------------------------------------------
# Runtime (task role) permissions. Gateways and migrator need no AWS API access at runtime.
# ---------------------------------------------------------------------------------------------------------------------
data "aws_iam_policy_document" "objects_runtime" {
  # api: read and write blobs. ListBucket on the prefix makes a missing key answer 404 instead of 403, which ObjectStorage
  # relies on to follow a blob moved by key re-encryption.
  statement {
    sid       = "ObjectsReadWrite"
    actions   = ["s3:GetObject", "s3:PutObject"]
    resources = ["${aws_s3_bucket.objects.arn}/${local.object_prefix}/*"]
  }
  statement {
    sid       = "ObjectsListPrefix"
    actions   = ["s3:ListBucket"]
    resources = [aws_s3_bucket.objects.arn]
    condition {
      test     = "StringLike"
      variable = "s3:prefix"
      values   = ["${local.object_prefix}/*"]
    }
  }
  statement {
    sid       = "ObjectsSseKms"
    actions   = ["kms:GenerateDataKey", "kms:Decrypt"]
    resources = [aws_kms_key.this["data"].arn]
    condition {
      test     = "StringEquals"
      variable = "kms:ViaService"
      values   = ["s3.${var.region}.amazonaws.com"]
    }
  }
  # AwsKmsMasterKeyProvider (Platform__KmsKeyId): tenant data keys are wrapped/unwrapped by this CMK. Every call must carry the
  # provider's encryption context key, so the role cannot use the key for anything else.
  statement {
    sid       = "AppMasterKeyEnvelopeOperations"
    actions   = ["kms:Encrypt", "kms:Decrypt"]
    resources = [aws_kms_key.this["app"].arn]
    condition {
      test     = "ForAllValues:StringEquals"
      variable = "kms:EncryptionContextKeys"
      values   = ["invoiceos:context"]
    }
    condition {
      test     = "Null"
      variable = "kms:EncryptionContextKeys"
      values   = ["false"]
    }
  }
}

locals {
  ksef_read_envs  = { for i, e in var.ksef_read_allowed_environments : "Gateway__AllowedEnvironments__${i}" => e }
  ksef_write_envs = { for i, e in var.ksef_write_allowed_environments : "Gateway__AllowedEnvironments__${i}" => e }
  read_has_demo   = contains(var.ksef_read_allowed_environments, "DEMO")
  write_has_demo  = contains(var.ksef_write_allowed_environments, "DEMO")

  # Shared by api and worker (compose anchor x-platform).
  platform_env = {
    Platform__BlobBucket   = aws_s3_bucket.objects.id
    Platform__BlobPrefix   = local.object_prefix
    Platform__BlobKmsKeyId = aws_kms_key.this["data"].arn
    Platform__KmsKeyId     = aws_kms_key.this["app"].arn
    Gateways__ReadBaseUrl  = local.gateway_read_url
    Gateways__WriteBaseUrl = local.gateway_write_url
    # One JSON object per log line: CloudWatch metric filters (monitoring.tf) read EventId/State fields.
    Logging__Console__FormatterName = "json"
  }
  platform_secrets = merge(
    {
      Gateways__ReadSecret  = local.s["gateway/read-hmac"]
      Gateways__WriteSecret = local.s["gateway/write-hmac"]
    },
    var.enable_demo_payments ? { Platform__DemoPaymentSecret = local.s["platform/demo-payment-secret"] } : {},
  )
  platform_secret_arns = concat(
    [local.s["gateway/read-hmac"], local.s["gateway/write-hmac"]],
    var.enable_demo_payments ? [local.s["platform/demo-payment-secret"]] : [],
  )

  service_defs = {
    api = {
      image   = local.images["api"]
      repo    = "api"
      command = null
      port    = 8080
      environment = merge(local.platform_env, {
        ASPNETCORE_ENVIRONMENT     = var.aspnetcore_environment
        Auth__Mode                 = "Oidc"
        Auth__Authority            = var.oidc_authority
        Auth__ClientId             = var.oidc_client_id
        Auth__RequireHttpsMetadata = "true"
        Auth__RequireMfa           = "true"
        Auth__SecureCookies        = "true"
        Auth__PublicOrigin         = "https://${var.public_hostname}"
        Http__ExposeOpenApi        = "false"
        }, {
        # Forwarded headers are trusted only from the ALB subnets.
        for i, c in module.network.public_subnet_cidrs : "Http__TrustedProxyNetworks__${i}" => c
      })
      secrets = merge(local.platform_secrets, {
        Database__App      = local.db_conn["app"]
        Auth__ClientSecret = local.s["auth/oidc-client-secret"]
      })
      secret_arns = concat(local.platform_secret_arns, [local.sdb["app"], local.s["auth/oidc-client-secret"]])
      task_policy = data.aws_iam_policy_document.objects_runtime.json
    }

    worker = {
      image   = local.images["worker"]
      repo    = "worker"
      command = null
      port    = null
      # Heartbeat written by the job loop; stale after 900 s (longer than any single round) → ECS replaces the task.
      health_check = ["CMD", "dotnet", "InvoiceOS.Worker.dll", "--healthcheck"]
      environment = merge(local.platform_env, {
        DOTNET_ENVIRONMENT                 = var.aspnetcore_environment
        Platform__AuditAnchorBucket        = aws_s3_bucket.audit_anchors.id
        Platform__AuditAnchorRetentionDays = tostring(var.audit_anchor_retention_days)
      })
      secrets = merge(local.platform_secrets, {
        Database__Worker = local.db_conn["worker"]
      })
      secret_arns = concat(local.platform_secret_arns, [local.sdb["worker"]])
      task_policy = data.aws_iam_policy_document.worker_runtime.json
    }

    gateway-read = {
      image   = local.images["gateway-read"]
      repo    = "gateway-read"
      command = null
      port    = 8080
      # Loopback probe of /health/live (liveness only; a DB outage must not replace the task).
      health_check = ["CMD", "dotnet", "InvoiceOS.KsefReadGateway.dll", "--healthcheck"]
      environment = merge(local.ksef_read_envs, {
        ASPNETCORE_ENVIRONMENT          = var.aspnetcore_environment
        Gateway__ActiveCredentialKeyRef = var.gateway_read_credential_key_ref
      })
      secrets = merge(
        {
          Gateway__Database                                                 = local.db_conn["gw-read"]
          Gateway__HmacSecret                                               = local.s["gateway/read-hmac"]
          "Gateway__CredentialKeys__${var.gateway_read_credential_key_ref}" = local.s["gateway/read-credential-key"]
        },
        local.read_has_demo ? { Gateway__SimulatorDatabase = local.db_conn["sim"] } : {},
      )
      secret_arns = concat(
        [local.sdb["gw-read"], local.s["gateway/read-hmac"], local.s["gateway/read-credential-key"]],
        local.read_has_demo ? [local.sdb["sim"]] : [],
      )
      task_policy = null
    }

    gateway-write = {
      image   = local.images["gateway-write"]
      repo    = "gateway-write"
      command = null
      port    = 8080
      # Loopback probe of /health/live (liveness only; a DB outage must not replace the task).
      health_check = ["CMD", "dotnet", "InvoiceOS.KsefWriteGateway.dll", "--healthcheck"]
      environment = merge(local.ksef_write_envs, {
        ASPNETCORE_ENVIRONMENT          = var.aspnetcore_environment
        Gateway__ActiveCredentialKeyRef = var.gateway_write_credential_key_ref
        # Release-level production send gate. "false" unless the operator explicitly opts in (validated variables).
        Gateway__ReleaseAllowsProductionSends = var.release_allows_production_sends ? "true" : "false"
      })
      secrets = merge(
        {
          Gateway__Database                                                  = local.db_conn["gw-write"]
          Gateway__HmacSecret                                                = local.s["gateway/write-hmac"]
          "Gateway__CredentialKeys__${var.gateway_write_credential_key_ref}" = local.s["gateway/write-credential-key"]
        },
        local.write_has_demo ? { Gateway__SimulatorDatabase = local.db_conn["sim"] } : {},
      )
      secret_arns = concat(
        [local.sdb["gw-write"], local.s["gateway/write-hmac"], local.s["gateway/write-credential-key"]],
        local.write_has_demo ? [local.sdb["sim"]] : [],
      )
      task_policy = null
    }

    # One-off: create/update runtime roles. Admin connection has no password; Npgsql reads PGPASSWORD, injected from the
    # RDS-managed master secret (verified: Npgsql 10.0.4 honours PGPASSWORD). Run once per environment and on password rotation.
    migrator-bootstrap = {
      image   = local.images["migrator"]
      repo    = "migrator"
      command = ["bootstrap-roles"]
      port    = null
      environment = {
        Bootstrap__AdminConnectionString = "Host=${aws_db_instance.this.address};Port=5432;Database=${local.db_name};Username=${local.db_master_username};SSL Mode=Require"
      }
      secrets = {
        PGPASSWORD                         = "${aws_db_instance.this.master_user_secret[0].secret_arn}:password::"
        Bootstrap__Passwords__Owner        = local.db_pass["owner"]
        Bootstrap__Passwords__App          = local.db_pass["app"]
        Bootstrap__Passwords__Worker       = local.db_pass["worker"]
        Bootstrap__Passwords__GatewayRead  = local.db_pass["gw-read"]
        Bootstrap__Passwords__GatewayWrite = local.db_pass["gw-write"]
        Bootstrap__Passwords__Simulator    = local.db_pass["sim"]
        Bootstrap__Passwords__Backup       = local.db_pass["backup"]
      }
      secret_arns = concat([aws_db_instance.this.master_user_secret[0].secret_arn], values(local.sdb))
      task_policy = null
    }

    # One-off: apply embedded, checksummed migrations as invoiceos_owner. Run by the release pipeline before services roll.
    migrator-migrate = {
      image       = local.images["migrator"]
      repo        = "migrator"
      command     = ["migrate"]
      port        = null
      environment = {}
      secrets     = { Database__Owner = local.db_conn["owner"] }
      secret_arns = [local.sdb["owner"]]
      task_policy = null
    }
  }

  # Security group per process (both migrator task definitions share the migrator SG).
  service_sg = {
    api                = "api"
    worker             = "worker"
    gateway-read       = "gateway-read"
    gateway-write      = "gateway-write"
    migrator-bootstrap = "migrator"
    migrator-migrate   = "migrator"
  }
}

module "svc" {
  source   = "./modules/fargate_service"
  for_each = local.service_defs

  name_prefix          = local.name
  service_key          = each.key
  account_id           = local.account_id
  region               = var.region
  cluster_arn          = aws_ecs_cluster.this.arn
  image                = each.value.image
  ecr_repository_arn   = aws_ecr_repository.this[each.value.repo].arn
  cpu                  = try(var.services[each.key].cpu, 512)
  memory               = try(var.services[each.key].memory, 1024)
  cpu_architecture     = var.cpu_architecture
  command              = each.value.command
  container_port       = each.value.port
  health_check_command = try(each.value.health_check, null)

  environment          = each.value.environment
  secrets              = each.value.secrets
  secret_arns          = each.value.secret_arns
  secrets_kms_key_arns = [aws_kms_key.this["secrets"].arn]

  logs_kms_key_arn   = aws_kms_key.this["logs"].arn
  log_retention_days = var.log_retention_days
  task_policy_json   = each.value.task_policy
  attach_task_policy = contains(["api", "worker"], each.key)

  desired_count        = try(var.services[each.key].desired_count, null)
  subnet_ids           = module.network.private_subnet_ids
  security_group_id    = aws_security_group.this[local.service_sg[each.key]].id
  target_group_arn     = each.key == "api" ? aws_lb_target_group.api.arn : null
  service_registry_arn = contains(["gateway-read", "gateway-write"], each.key) ? aws_service_discovery_service.gateway[each.key].arn : null

  depends_on = [aws_lb_listener.https]
}
