# Object storage for originals and generated artefacts.
#
# The application stores objects through IBlobStore: envelope-encrypted blobs (AES-GCM, per-tenant data keys) written
# immutably and shared by api and worker. This reference deploys FileSystemBlobStore on EFS, mounted at /data/blobs in
# api and worker exactly like the compose volume (Platform__StorageRoot).
# The code also has S3BlobStore (src/Infrastructure/Storage/S3BlobStore.cs, selected by Platform__BlobBucket, optional
# Platform__BlobPrefix / Platform__BlobKmsKeyId; write-once via If-None-Match, SHA-256 checksums; tested against LocalStack).
# Switching this reference to it (private SSE-KMS, versioned, TLS-only bucket with a noncurrent-version expiry, api/worker
# IAM limited to Get/Put/Delete/List on the bucket, EFS removed) is not done here yet: it is a separate, reviewed change.

resource "aws_efs_file_system" "objects" {
  creation_token   = "${local.name}-objects"
  encrypted        = true
  kms_key_id       = aws_kms_key.this["data"].arn
  performance_mode = "generalPurpose"
  throughput_mode  = "elastic"

  lifecycle_policy {
    transition_to_ia = var.object_store_ia_transition
  }
  lifecycle_policy {
    transition_to_primary_storage_class = "AFTER_1_ACCESS"
  }

  protection {
    replication_overwrite = "ENABLED"
  }

  tags = { Name = "${local.name}-objects" }

  lifecycle {
    prevent_destroy = true
  }
}

# Daily AWS Backup of the object store (default backup plan of EFS automatic backups, 35-day retention).
resource "aws_efs_backup_policy" "objects" {
  file_system_id = aws_efs_file_system.objects.id
  backup_policy {
    status = "ENABLED"
  }
}

resource "aws_efs_mount_target" "objects" {
  count           = var.az_count
  file_system_id  = aws_efs_file_system.objects.id
  subnet_id       = module.network.isolated_subnet_ids[count.index]
  security_groups = [aws_security_group.this["efs"].id]
}

# Access point pins the POSIX identity to the non-root app user of the official .NET images (APP_UID 1654) and a fixed root.
resource "aws_efs_access_point" "objects" {
  file_system_id = aws_efs_file_system.objects.id
  posix_user {
    uid = 1654
    gid = 1654
  }
  root_directory {
    path = "/objects"
    creation_info {
      owner_uid   = 1654
      owner_gid   = 1654
      permissions = "0750"
    }
  }
  tags = { Name = "${local.name}-objects" }
}

data "aws_iam_policy_document" "efs" {
  statement {
    sid     = "ApiAndWorkerViaAccessPointOnly"
    actions = ["elasticfilesystem:ClientMount", "elasticfilesystem:ClientWrite"]
    principals {
      type        = "AWS"
      identifiers = [module.svc["api"].task_role_arn, module.svc["worker"].task_role_arn]
    }
    resources = [aws_efs_file_system.objects.arn]
    condition {
      test     = "StringEquals"
      variable = "elasticfilesystem:AccessPointArn"
      values   = [aws_efs_access_point.objects.arn]
    }
    condition {
      test     = "Bool"
      variable = "aws:SecureTransport"
      values   = ["true"]
    }
  }
  statement {
    sid     = "DenyUnencryptedTransport"
    effect  = "Deny"
    actions = ["*"]
    principals {
      type        = "*"
      identifiers = ["*"]
    }
    resources = [aws_efs_file_system.objects.arn]
    condition {
      test     = "Bool"
      variable = "aws:SecureTransport"
      values   = ["false"]
    }
  }
}

resource "aws_efs_file_system_policy" "objects" {
  file_system_id = aws_efs_file_system.objects.id
  policy         = data.aws_iam_policy_document.efs.json
}

# ---------------------------------------------------------------------------------------------------------------------
# Container registry: one repository per deployed process, immutable tags, scan on push, CMK encryption.
# ---------------------------------------------------------------------------------------------------------------------
resource "aws_ecr_repository" "this" {
  for_each             = toset(local.image_targets)
  name                 = "${local.name}/${each.key}"
  image_tag_mutability = "IMMUTABLE"

  image_scanning_configuration {
    scan_on_push = true
  }

  encryption_configuration {
    encryption_type = "KMS"
    kms_key         = aws_kms_key.this["data"].arn
  }

  tags = { Service = each.key }
}

resource "aws_ecr_lifecycle_policy" "this" {
  for_each   = aws_ecr_repository.this
  repository = each.value.name
  policy = jsonencode({
    rules = [
      {
        rulePriority = 1
        description  = "Expire untagged images after 14 days"
        selection    = { tagStatus = "untagged", countType = "sinceImagePushed", countUnit = "days", countNumber = 14 }
        action       = { type = "expire" }
      },
      {
        rulePriority = 2
        description  = "Keep the most recent ${var.ecr_keep_image_count} release images"
        selection    = { tagStatus = "any", countType = "imageCountMoreThan", countNumber = var.ecr_keep_image_count }
        action       = { type = "expire" }
      },
    ]
  })
}
