# InvoiceOS — AWS EU reference environment. NOTHING in this directory has been applied by the coding agent.
# Terraform >= 1.10: S3 backend native locking (use_lockfile) and cross-variable validation rules.
terraform {
  required_version = ">= 1.10.0, < 2.0.0"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.75"
    }
  }

  # Partial backend configuration: supply the values at init time, never commit them.
  #   terraform init -backend-config=backend.hcl
  # backend.hcl (example, placeholders only):
  #   bucket       = "<state-bucket-in-the-tooling-account>"
  #   key          = "invoiceos/<environment>/terraform.tfstate"
  #   region       = "eu-central-1"
  #   encrypt      = true
  #   kms_key_id   = "<arn of a CMK dedicated to Terraform state>"
  #   use_lockfile = true # S3 conditional-write lock object; no DynamoDB table
  # The state bucket must be versioned, private and SSE-KMS encrypted, separate from application data. State holds resource ids and
  # secret ARNs but no secret values: secret values are never written by Terraform (see README "Secrets").
  backend "s3" {}
}
