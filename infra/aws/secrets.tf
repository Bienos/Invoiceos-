# Secrets Manager entries. Terraform creates ONLY the containers (name, CMK, description) — never a value, so no secret ever
# appears in plan output or state. Operators populate values out of band (README "Secrets"), e.g.
#   aws secretsmanager put-secret-value --secret-id <arn> --secret-string file://<value-file>
# The list mirrors the secret settings of infra/local/compose.yaml, one entry per process-scoped secret:
#
#   db/<role>              JSON {"password": "...", "connection_string": "Host=<rds>;Port=5432;Database=invoiceos;Username=<role>;Password=...;SSL Mode=Require"}
#                          roles: owner (migrator), app (api), worker, gw-read, gw-write, sim (gateways, DEMO simulator only).
#                          "password" feeds Bootstrap__Passwords__* of bootstrap-roles; "connection_string" feeds the runtime process.
#   auth/oidc-client-secret       Auth__ClientSecret (api)
#   platform/master-key           Platform__LocalMasterKey, base64 256-bit (api, worker) — see README blocker on KMS provider
#   platform/demo-payment-secret  Platform__DemoPaymentSecret (api, worker) — only when enable_demo_payments (never Production)
#   gateway/read-hmac             Gateways__ReadSecret (api, worker) == Gateway__HmacSecret (gateway-read), >= 32 chars
#   gateway/write-hmac            Gateways__WriteSecret (api, worker) == Gateway__HmacSecret (gateway-write), >= 32 chars
#   gateway/read-credential-key   Gateway__CredentialKeys__<ref> (gateway-read only), base64 256-bit
#   gateway/write-credential-key  Gateway__CredentialKeys__<ref> (gateway-write only), base64 256-bit
# The RDS master password is generated and rotated by RDS itself (manage_master_user_password) in its own secret.
locals {
  db_roles = {
    owner    = "invoiceos_owner"
    app      = "invoiceos_app"
    worker   = "invoiceos_worker"
    gw-read  = "invoiceos_gw_read"
    gw-write = "invoiceos_gw_write"
    sim      = "invoiceos_sim"
  }

  secret_defs = merge(
    { for k, role in local.db_roles : "db/${k}" => "PostgreSQL role ${role}: JSON {password, connection_string}" },
    {
      "auth/oidc-client-secret"      = "OIDC confidential client secret of the BFF (Auth__ClientSecret)"
      "platform/master-key"          = "Envelope-encryption master key, base64 256-bit (Platform__LocalMasterKey)"
      "gateway/read-hmac"            = "HMAC secret shared by api/worker and the KSeF read gateway (>= 32 chars)"
      "gateway/write-hmac"           = "HMAC secret shared by api/worker and the KSeF write gateway (>= 32 chars)"
      "gateway/read-credential-key"  = "KSeF credential sealing key of the read gateway, base64 256-bit"
      "gateway/write-credential-key" = "KSeF credential sealing key of the write gateway, base64 256-bit"
    },
    var.enable_demo_payments ? { "platform/demo-payment-secret" = "Signing secret of the DEMO payment provider (synthetic webhooks only)" } : {},
  )
}

resource "aws_secretsmanager_secret" "this" {
  for_each                = local.secret_defs
  name                    = "${local.name}/${each.key}"
  description             = each.value
  kms_key_id              = aws_kms_key.this["secrets"].arn
  recovery_window_in_days = 30
  tags                    = { SecretScope = split("/", each.key)[0] }
}

locals {
  s   = { for k, v in aws_secretsmanager_secret.this : k => v.arn }
  sdb = { for k, _ in local.db_roles : k => aws_secretsmanager_secret.this["db/${k}"].arn }
  # ECS valueFrom for a JSON key of a secret: <arn>:<json-key>:<version-stage>:<version-id>
  db_conn = { for k, arn in local.sdb : k => "${arn}:connection_string::" }
  db_pass = { for k, arn in local.sdb : k => "${arn}:password::" }
}
