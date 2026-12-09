# One security group per process; rules are explicit and directional (no "allow all within VPC").
#
#   internet ──443/80──▶ ALB ──8080──▶ api ──8080──▶ gateway-read  ──443 (NAT)──▶ KSeF (MF TEST/PROD, allowlist: README)
#                                       │  └─8080──▶ gateway-write ──443 (NAT)──▶ KSeF
#                                       └─443 (NAT)──▶ OIDC provider
#                                  worker ──8080──▶ gateway-read / gateway-write   (no internet egress)
#   api, worker, gateways, migrator ──5432──▶ RDS        api, worker ──2049──▶ EFS (encrypted objects)
#   every task ──443──▶ VPC endpoints (ECR, Logs, Secrets Manager, KMS) and S3 gateway endpoint (ECR layers)
locals {
  sg_names = {
    alb           = "Public ALB: HTTPS (and HTTP redirect) from alb_ingress_cidrs; forwards to api only"
    api           = "API/BFF tasks: from ALB only"
    worker        = "Worker tasks: no inbound"
    gateway-read  = "KSeF read gateway: from api and worker only"
    gateway-write = "KSeF write gateway: from api and worker only"
    migrator      = "Migrator one-off tasks: no inbound"
    rds           = "RDS PostgreSQL: 5432 from InvoiceOS processes only"
    efs           = "EFS object store: NFS from api and worker only"
  }
  task_sgs = ["api", "worker", "gateway-read", "gateway-write", "migrator"]
}

resource "aws_security_group" "this" {
  for_each    = local.sg_names
  name        = "${local.name}-${each.key}"
  description = each.value
  vpc_id      = module.network.vpc_id
  tags        = { Name = "${local.name}-${each.key}" }
  lifecycle {
    create_before_destroy = true
  }
}

locals {
  sg = { for k, v in aws_security_group.this : k => v.id }

  # [source sg, destination sg, port, description]
  sg_links = [
    ["alb", "api", 8080, "ALB to API"],
    ["api", "gateway-read", 8080, "API to KSeF read gateway (credential registration, status)"],
    ["api", "gateway-write", 8080, "API to KSeF write gateway (credential registration)"],
    ["worker", "gateway-read", 8080, "Worker to KSeF read gateway (sync, export)"],
    ["worker", "gateway-write", 8080, "Worker to KSeF write gateway (invoice submission, reconciliation)"],
    ["api", "rds", 5432, "API (invoiceos_app) to PostgreSQL"],
    ["worker", "rds", 5432, "Worker (invoiceos_worker) to PostgreSQL"],
    ["gateway-read", "rds", 5432, "Read gateway (invoiceos_gw_read, invoiceos_sim) to PostgreSQL"],
    ["gateway-write", "rds", 5432, "Write gateway (invoiceos_gw_write, invoiceos_sim) to PostgreSQL"],
    ["migrator", "rds", 5432, "Migrator (owner/bootstrap) to PostgreSQL"],
    ["api", "efs", 2049, "API to encrypted object store"],
    ["worker", "efs", 2049, "Worker to encrypted object store"],
  ]
}

resource "aws_vpc_security_group_egress_rule" "link" {
  for_each                     = { for l in local.sg_links : "${l[0]}->${l[1]}" => l }
  security_group_id            = local.sg[each.value[0]]
  referenced_security_group_id = local.sg[each.value[1]]
  ip_protocol                  = "tcp"
  from_port                    = each.value[2]
  to_port                      = each.value[2]
  description                  = each.value[3]
}

resource "aws_vpc_security_group_ingress_rule" "link" {
  for_each                     = { for l in local.sg_links : "${l[0]}->${l[1]}" => l }
  security_group_id            = local.sg[each.value[1]]
  referenced_security_group_id = local.sg[each.value[0]]
  ip_protocol                  = "tcp"
  from_port                    = each.value[2]
  to_port                      = each.value[2]
  description                  = each.value[3]
}

# Public entry: HTTPS, plus HTTP solely to redirect to HTTPS.
resource "aws_vpc_security_group_ingress_rule" "alb" {
  for_each          = { for p in setproduct([443, 80], var.alb_ingress_cidrs) : "${p[0]}-${p[1]}" => p }
  security_group_id = local.sg["alb"]
  ip_protocol       = "tcp"
  from_port         = each.value[0]
  to_port           = each.value[0]
  cidr_ipv4         = each.value[1]
  description       = each.value[0] == 443 ? "HTTPS from clients" : "HTTP from clients (redirected to HTTPS)"
}

# AWS APIs through VPC endpoints (interface endpoints via their SG, S3 via the gateway endpoint prefix list).
resource "aws_vpc_security_group_egress_rule" "endpoints" {
  for_each                     = toset(local.task_sgs)
  security_group_id            = local.sg[each.key]
  referenced_security_group_id = module.network.endpoint_security_group_id
  ip_protocol                  = "tcp"
  from_port                    = 443
  to_port                      = 443
  description                  = "AWS APIs via interface VPC endpoints"
}

resource "aws_vpc_security_group_egress_rule" "s3_endpoint" {
  for_each          = toset(local.task_sgs)
  security_group_id = local.sg[each.key]
  prefix_list_id    = module.network.s3_prefix_list_id
  ip_protocol       = "tcp"
  from_port         = 443
  to_port           = 443
  description       = "ECR image layers via S3 gateway endpoint"
}

# Internet egress through NAT, HTTPS only, and only for processes that must leave AWS:
#   api           → managed OIDC provider (discovery, token and JWKS endpoints)
#   gateway-read  → KSeF (MF) API hosts
#   gateway-write → KSeF (MF) API hosts
# Security groups cannot filter by host name; restrict destinations with an egress firewall allowlist (README "Egress").
resource "aws_vpc_security_group_egress_rule" "internet_https" {
  for_each          = toset(["api", "gateway-read", "gateway-write"])
  security_group_id = local.sg[each.key]
  #trivy:ignore:AVD-AWS-0104 Destination host names (OIDC issuer, KSeF API) are not IP-stable; HTTPS-only via NAT, host allowlist via egress firewall (README).
  cidr_ipv4   = "0.0.0.0/0"
  ip_protocol = "tcp"
  from_port   = 443
  to_port     = 443
  description = each.key == "api" ? "HTTPS to the OIDC provider via NAT" : "HTTPS to KSeF via NAT"
}
