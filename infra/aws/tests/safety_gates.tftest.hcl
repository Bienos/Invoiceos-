# Offline tests: `terraform test` with a MOCKED AWS provider (no credentials, no network, nothing created).
# They check the production-safety defaults and that live-mutation gates refuse unsafe combinations.

mock_provider "aws" {
  override_during = plan

  mock_data "aws_availability_zones" {
    defaults = {
      names = ["eu-central-1a", "eu-central-1b", "eu-central-1c"]
    }
  }
  mock_data "aws_iam_policy_document" {
    defaults = {
      json = "{\"Version\":\"2012-10-17\",\"Statement\":[]}"
    }
  }
  mock_data "aws_partition" {
    defaults = {
      partition = "aws"
    }
  }
  mock_resource "aws_db_instance" {
    defaults = {
      address = "db.invalid"
      master_user_secret = [{
        kms_key_id    = "arn:aws:kms:eu-central-1:000000000000:key/00000000-0000-0000-0000-000000000000"
        secret_arn    = "arn:aws:secretsmanager:eu-central-1:000000000000:secret:rds-master-AAAAAA"
        secret_status = "active"
      }]
    }
  }
  mock_resource "aws_ecr_repository" {
    defaults = {
      repository_url = "000000000000.dkr.ecr.eu-central-1.amazonaws.com/invoiceos-test/mock"
      arn            = "arn:aws:ecr:eu-central-1:000000000000:repository/invoiceos-test/mock"
    }
  }
  mock_resource "aws_secretsmanager_secret" {
    defaults = {
      arn = "arn:aws:secretsmanager:eu-central-1:000000000000:secret:mock-AAAAAA"
    }
  }
  mock_resource "aws_kms_key" {
    defaults = {
      arn = "arn:aws:kms:eu-central-1:000000000000:key/00000000-0000-0000-0000-000000000000"
    }
  }
  mock_resource "aws_sns_topic" {
    defaults = {
      arn = "arn:aws:sns:eu-central-1:000000000000:mock-alarms"
    }
  }
  mock_resource "aws_iam_role" {
    defaults = {
      arn = "arn:aws:iam::000000000000:role/mock"
    }
  }
}

# Distinct ARNs for the secrets whose separation is asserted (the mock default gives every secret the same ARN).
override_resource {
  override_during = plan
  target          = aws_secretsmanager_secret.this["gateway/write-hmac"]
  values          = { arn = "arn:aws:secretsmanager:eu-central-1:000000000000:secret:write-hmac-AAAAAA" }
}
override_resource {
  override_during = plan
  target          = aws_secretsmanager_secret.this["gateway/write-credential-key"]
  values          = { arn = "arn:aws:secretsmanager:eu-central-1:000000000000:secret:write-key-AAAAAA" }
}
override_resource {
  override_during = plan
  target          = aws_secretsmanager_secret.this["gateway/read-credential-key"]
  values          = { arn = "arn:aws:secretsmanager:eu-central-1:000000000000:secret:read-key-AAAAAA" }
}
override_resource {
  override_during = plan
  target          = aws_secretsmanager_secret.this["db/gw-write"]
  values          = { arn = "arn:aws:secretsmanager:eu-central-1:000000000000:secret:db-gw-write-AAAAAA" }
}
override_resource {
  override_during = plan
  target          = aws_secretsmanager_secret.this["db/owner"]
  values          = { arn = "arn:aws:secretsmanager:eu-central-1:000000000000:secret:db-owner-AAAAAA" }
}
override_resource {
  override_during = plan
  target          = aws_secretsmanager_secret.this["auth/oidc-client-secret"]
  values          = { arn = "arn:aws:secretsmanager:eu-central-1:000000000000:secret:oidc-AAAAAA" }
}

variables {
  audit_anchor_retention_days = 30
  aws_account_id              = "000000000000"
  environment                 = "test"
  public_hostname             = "invoiceos.example.com"
  acm_certificate_arn         = "arn:aws:acm:eu-central-1:000000000000:certificate/00000000-0000-0000-0000-000000000000"
  oidc_authority              = "https://idp.example.com/realms/invoiceos"
  oidc_client_id              = "invoiceos-bff"
  release_image_tag           = "0123456789abcdef0123456789abcdef01234567"
}

run "defaults_are_safe" {
  command = plan

  assert {
    condition     = local.service_defs["gateway-write"].environment["Gateway__ReleaseAllowsProductionSends"] == "false"
    error_message = "Production sends must be disabled by default."
  }
  assert {
    condition     = !contains(values(local.service_defs["gateway-write"].environment), "PROD") && !contains(values(local.service_defs["gateway-read"].environment), "PROD")
    error_message = "KSeF PROD must not be an allowed environment by default."
  }
  assert {
    condition     = !contains(keys(local.service_defs["api"].secrets), "Platform__DemoPaymentSecret") && !contains(keys(local.secret_defs), "platform/demo-payment-secret")
    error_message = "DEMO payments must not be configured by default."
  }
  assert {
    condition     = local.service_defs["api"].environment["Auth__SecureCookies"] == "true" && local.service_defs["api"].environment["Auth__RequireMfa"] == "true"
    error_message = "Secure cookies and MFA must be enforced."
  }
  assert {
    condition     = aws_db_parameter_group.this.parameter != null
    error_message = "Parameter group must exist."
  }
  assert {
    condition     = one([for p in aws_db_parameter_group.this.parameter : p.value if p.name == "rds.force_ssl"]) == "1"
    error_message = "rds.force_ssl must be 1."
  }
  assert {
    condition     = one([for p in aws_db_parameter_group.this.parameter : p.value if p.name == "log_parameter_max_length"]) == "0" && one([for p in aws_db_parameter_group.this.parameter : p.value if p.name == "log_statement"]) == "none"
    error_message = "Statement text and bind parameters must not be logged."
  }
  assert {
    condition     = aws_db_instance.this.manage_master_user_password == true && aws_db_instance.this.storage_encrypted && aws_db_instance.this.deletion_protection && aws_db_instance.this.backup_retention_period == 35
    error_message = "RDS must use managed master password, encryption, deletion protection and 35-day PITR by default."
  }
  assert {
    condition     = alltrue([for r in aws_ecr_repository.this : r.image_tag_mutability == "IMMUTABLE"])
    error_message = "ECR tags must be immutable."
  }
  assert {
    condition     = toset(keys(aws_vpc_security_group_egress_rule.internet_https)) == toset(["api", "gateway-read", "gateway-write"])
    error_message = "Only api (OIDC) and the gateways (KSeF) may egress to the internet; worker and migrator may not."
  }
  assert {
    condition     = toset(keys(aws_vpc_security_group_ingress_rule.link)) == toset(["alb->api", "api->gateway-read", "api->gateway-write", "worker->gateway-read", "worker->gateway-write", "api->rds", "worker->rds", "gateway-read->rds", "gateway-write->rds", "migrator->rds"])
    error_message = "Unexpected security group link."
  }
  assert {
    condition     = local.secret_defs["gateway/read-hmac"] != null && local.secret_defs["gateway/write-hmac"] != null && local.secret_defs["gateway/read-credential-key"] != null && local.secret_defs["gateway/write-credential-key"] != null
    error_message = "Read and write gateways need separate HMAC and sealing-key secrets."
  }
  assert {
    condition     = !contains(keys(local.service_defs["gateway-read"].secrets), "Gateway__ReleaseAllowsProductionSends") && !contains(keys(local.service_defs["gateway-read"].environment), "Gateway__ReleaseAllowsProductionSends")
    error_message = "The production send gate is a write-gateway setting only (the read gateway refuses it)."
  }
  assert {
    condition     = length(setintersection(toset(local.service_defs["gateway-read"].secret_arns), toset([local.s["gateway/write-hmac"], local.s["gateway/write-credential-key"], local.sdb["gw-write"]]))) == 0
    error_message = "The read gateway's execution role must not be able to read write-gateway secrets."
  }
  assert {
    condition     = length(setintersection(toset(local.service_defs["worker"].secret_arns), toset([local.s["auth/oidc-client-secret"], local.s["gateway/write-credential-key"], local.s["gateway/read-credential-key"], local.sdb["owner"]]))) == 0
    error_message = "The worker must not read the OIDC client secret, gateway sealing keys or the owner credential."
  }
  assert {
    condition     = !anytrue([for k, v in local.service_defs["gateway-read"].secrets : strcontains(k, "w1")]) && !anytrue([for k, v in local.service_defs["gateway-write"].secrets : strcontains(k, "r1")])
    error_message = "Each gateway gets only its own credential sealing key."
  }
}

run "prod_environment_requires_opt_in" {
  command = plan
  variables {
    ksef_write_allowed_environments = ["PROD"]
  }
  expect_failures = [var.ksef_write_allowed_environments]
}

run "production_sends_require_prod_opt_in" {
  command = plan
  variables {
    release_allows_production_sends = true
  }
  expect_failures = [var.release_allows_production_sends]
}

run "demo_payments_refused_in_production" {
  command = plan
  variables {
    enable_demo_payments = true
  }
  expect_failures = [var.enable_demo_payments]
}

run "non_eu_region_refused" {
  command = plan
  variables {
    region = "us-east-1"
  }
  expect_failures = [var.region]
}

run "explicit_production_opt_in_is_wired" {
  command = plan
  variables {
    ksef_production_enabled         = true
    ksef_write_allowed_environments = ["PROD"]
    release_allows_production_sends = true
  }
  assert {
    condition     = local.service_defs["gateway-write"].environment["Gateway__ReleaseAllowsProductionSends"] == "true" && local.service_defs["gateway-write"].environment["Gateway__AllowedEnvironments__0"] == "PROD"
    error_message = "Explicit opt-in must reach the write gateway task definition."
  }
  assert {
    condition     = !contains(keys(local.service_defs["gateway-write"].secrets), "Gateway__SimulatorDatabase")
    error_message = "Without DEMO the simulator database credential must not be injected."
  }
}

run "worker_liveness_and_job_backlog_are_monitored" {
  command = plan

  assert {
    condition     = local.service_defs["worker"].health_check == ["CMD", "dotnet", "InvoiceOS.Worker.dll", "--healthcheck"]
    error_message = "The worker must have a heartbeat health check."
  }
  assert {
    condition     = local.service_defs["gateway-read"].health_check[3] == "--healthcheck" && local.service_defs["gateway-write"].health_check[2] == "InvoiceOS.KsefWriteGateway.dll"
    error_message = "Both gateways must have a container health check."
  }
  assert {
    condition     = local.platform_env["Logging__Console__FormatterName"] == "json"
    error_message = "API and worker must log one JSON object per line (metric filters depend on it)."
  }
  assert {
    condition     = aws_cloudwatch_log_metric_filter.job_oldest_ready.pattern == "{ $.EventId = 4100 }" && aws_cloudwatch_log_metric_filter.job_oldest_ready.metric_transformation[0].value == "$.State.OldestReadySeconds"
    error_message = "Backlog metric filter must read the JobBacklog line."
  }
  assert {
    condition     = aws_cloudwatch_metric_alarm.job_backlog_age.treat_missing_data == "breaching" && aws_cloudwatch_metric_alarm.job_backlog_age.threshold == 900
    error_message = "A silent worker must alarm; default backlog threshold is 900 s."
  }
}

run "audit_anchors_are_write_once_and_worker_cannot_delete" {
  command = plan

  assert {
    condition     = aws_s3_bucket.audit_anchors.object_lock_enabled == true && aws_s3_bucket.audit_anchors.force_destroy == false
    error_message = "The audit anchor bucket must have Object Lock enabled and must not be force-destroyable."
  }
  assert {
    condition     = one(aws_s3_bucket_object_lock_configuration.audit_anchors.rule).default_retention[0].mode == "COMPLIANCE"
    error_message = "Audit anchors must default to COMPLIANCE-mode retention."
  }
  assert {
    condition     = alltrue([for st in data.aws_iam_policy_document.worker_runtime.statement : alltrue([for a in st.actions : a != "s3:*" && (!startswith(a, "s3:Delete") || (st.sid == "ObjectsDelete" && a == "s3:DeleteObject"))])]) && contains(flatten([for st in data.aws_iam_policy_document.worker_runtime.statement : st.actions]), "s3:PutObjectRetention")
    error_message = "The worker may write and lock anchors but must not delete them."
  }
  assert {
    condition     = local.service_defs["worker"].environment["Platform__AuditAnchorRetentionDays"] == "30" && !contains(keys(local.service_defs["api"].environment), "Platform__AuditAnchorBucket")
    error_message = "Only the worker is configured with the anchor bucket and its retention."
  }
}

run "audit_anchor_retention_has_no_silent_default" {
  command = plan
  variables {
    audit_anchor_retention_days = 0
  }
  expect_failures = [var.audit_anchor_retention_days]
}

run "objects_live_in_a_private_kms_encrypted_versioned_bucket" {
  command = plan

  assert {
    condition     = local.service_defs["api"].environment["Platform__BlobPrefix"] == "objects" && local.service_defs["worker"].environment["Platform__BlobPrefix"] == "objects" && !contains(keys(local.service_defs["api"].environment), "Platform__StorageRoot")
    error_message = "api and worker must use the S3 blob store under the objects/ prefix (no filesystem store)."
  }
  assert {
    condition     = one(aws_s3_bucket_versioning.objects.versioning_configuration).status == "Enabled" && aws_s3_bucket.objects.force_destroy == false
    error_message = "The objects bucket must be versioned and not force-destroyable."
  }
  assert {
    condition     = one(one(aws_s3_bucket_server_side_encryption_configuration.objects.rule).apply_server_side_encryption_by_default).sse_algorithm == "aws:kms"
    error_message = "The objects bucket must default to SSE-KMS."
  }
  assert {
    condition     = aws_s3_bucket_public_access_block.objects.block_public_acls && aws_s3_bucket_public_access_block.objects.block_public_policy && aws_s3_bucket_public_access_block.objects.ignore_public_acls && aws_s3_bucket_public_access_block.objects.restrict_public_buckets
    error_message = "The objects bucket must block all public access."
  }
  assert {
    condition     = contains([for st in data.aws_iam_policy_document.objects_bucket.statement : st.sid], "DenyInsecureTransport") && contains([for st in data.aws_iam_policy_document.objects_bucket.statement : st.sid], "DenyOtherEncryptionKeys")
    error_message = "The objects bucket policy must refuse plain HTTP and other encryption keys."
  }
  assert {
    condition     = !contains(flatten([for st in data.aws_iam_policy_document.objects_runtime.statement : st.actions]), "s3:DeleteObject") && contains(flatten([for st in data.aws_iam_policy_document.worker_runtime.statement : st.actions]), "s3:DeleteObject")
    error_message = "Only the worker deletes blobs; the api reads and writes."
  }
  assert {
    condition     = alltrue([for st in data.aws_iam_policy_document.objects_runtime.statement : alltrue([for a in st.actions : a != "s3:*" && a != "kms:*"])])
    error_message = "Object-store permissions must be explicit actions."
  }
}

run "object_recovery_window_is_bounded" {
  command = plan
  variables {
    object_store_noncurrent_version_days = 0
  }
  expect_failures = [var.object_store_noncurrent_version_days]
}
