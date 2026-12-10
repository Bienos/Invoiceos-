locals {
  name       = "${var.project}-${var.environment}"
  account_id = var.aws_account_id
  partition  = data.aws_partition.current.partition
  azs        = slice(data.aws_availability_zones.available.names, 0, var.az_count)

  common_tags = {
    Project            = var.project
    Environment        = var.environment
    Stack              = "${var.project}-${var.environment}"
    Owner              = var.owner_tag
    CostCenter         = var.cost_center_tag
    ManagedBy          = "terraform"
    DataClassification = "financial-confidential"
    DataResidency      = "eu"
  }

  # Container images: one repository per deployed process (deploy/Dockerfile targets), immutable release tag.
  image_targets = ["api", "worker", "gateway-read", "gateway-write", "migrator"]
  images        = { for t in local.image_targets : t => "${aws_ecr_repository.this[t].repository_url}:${var.release_image_tag}" }

  # Private service discovery for the KSeF gateways (plain HTTP inside the VPC; every request is HMAC-signed by the caller).
  gateway_read_url  = "http://gateway-read.${aws_service_discovery_private_dns_namespace.this.name}:8080/"
  gateway_write_url = "http://gateway-write.${aws_service_discovery_private_dns_namespace.this.name}:8080/"

  # Key prefix of the encrypted blobs in the objects bucket (S3BlobStore, Platform__BlobPrefix); IAM is scoped to it.
  object_prefix = "objects"

  # Database connection: TLS required by the server (rds.force_ssl=1). The connection strings themselves live in Secrets Manager.
  db_name            = "invoiceos"
  db_master_username = "invoiceos_bootstrap"
}

module "network" {
  source             = "./modules/network"
  name               = local.name
  account_id         = local.account_id
  region             = var.region
  vpc_cidr           = var.vpc_cidr
  azs                = local.azs
  single_nat_gateway = var.single_nat_gateway
  logs_kms_key_arn   = aws_kms_key.this["logs"].arn
  log_retention_days = var.log_retention_days
}

resource "aws_ce_cost_allocation_tag" "this" {
  for_each = var.activate_cost_allocation_tags ? toset(["Project", "Environment", "Stack", "CostCenter", "Service"]) : toset([])
  tag_key  = each.key
  status   = "Active"
}
