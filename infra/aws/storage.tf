# Object storage for originals and generated artefacts.
#
# The application stores objects through IBlobStore: envelope-encrypted blobs (AES-GCM, per-tenant data keys) written
# once and shared by api and worker. This reference uses S3BlobStore (src/Infrastructure/Storage/S3BlobStore.cs), selected by
# Platform__BlobBucket with Platform__BlobPrefix and Platform__BlobKmsKeyId (ecs.tf): PutObject with If-None-Match: * (an
# existing key is never overwritten), SHA-256 checksums, SSE-KMS with the `data` CMK on top of the application envelope.
#
# Recovery: versioning keeps a deleted object as a noncurrent version for object_store_noncurrent_version_days (default 35,
# the retention the former EFS backup plan had); after that S3 expires it. Erasure and key re-encryption delete blobs on
# purpose, so this window is also how long a deleted ciphertext can still be recovered by an operator (privacy notes R-3).
# No storage-class transitions: the objects are mostly small XML/CSV files, below the 128 KB minimum billable size of the
# Infrequent Access classes, where a transition would cost more than it saves.

#trivy:ignore:AVD-AWS-0089 Data-plane access is recorded by CloudTrail S3 data events (README "Logging"); a log bucket per bucket is not deployed.
resource "aws_s3_bucket" "objects" {
  bucket_prefix = "${local.name}-objects-"
  force_destroy = false

  tags = { Name = "${local.name}-objects" }

  lifecycle {
    prevent_destroy = true
  }
}

resource "aws_s3_bucket_versioning" "objects" {
  bucket = aws_s3_bucket.objects.id
  versioning_configuration {
    status = "Enabled"
  }
}

resource "aws_s3_bucket_public_access_block" "objects" {
  bucket                  = aws_s3_bucket.objects.id
  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_ownership_controls" "objects" {
  bucket = aws_s3_bucket.objects.id
  rule {
    object_ownership = "BucketOwnerEnforced"
  }
}

resource "aws_s3_bucket_server_side_encryption_configuration" "objects" {
  bucket = aws_s3_bucket.objects.id
  rule {
    apply_server_side_encryption_by_default {
      sse_algorithm     = "aws:kms"
      kms_master_key_id = aws_kms_key.this["data"].arn
    }
    bucket_key_enabled = true
  }
}

resource "aws_s3_bucket_lifecycle_configuration" "objects" {
  bucket = aws_s3_bucket.objects.id

  rule {
    id     = "noncurrent-versions-and-incomplete-uploads"
    status = "Enabled"
    filter {}
    noncurrent_version_expiration {
      noncurrent_days = var.object_store_noncurrent_version_days
    }
    expiration {
      expired_object_delete_marker = true
    }
    abort_incomplete_multipart_upload {
      days_after_initiation = 1
    }
  }

  depends_on = [aws_s3_bucket_versioning.objects]
}

data "aws_iam_policy_document" "objects_bucket" {
  statement {
    sid     = "DenyInsecureTransport"
    effect  = "Deny"
    actions = ["s3:*"]
    principals {
      type        = "*"
      identifiers = ["*"]
    }
    resources = [aws_s3_bucket.objects.arn, "${aws_s3_bucket.objects.arn}/*"]
    condition {
      test     = "Bool"
      variable = "aws:SecureTransport"
      values   = ["false"]
    }
  }
  # Objects must be written with SSE-KMS under the `data` key (the application sends it explicitly; see Platform__BlobKmsKeyId).
  statement {
    sid     = "DenyOtherEncryptionKeys"
    effect  = "Deny"
    actions = ["s3:PutObject"]
    principals {
      type        = "*"
      identifiers = ["*"]
    }
    resources = ["${aws_s3_bucket.objects.arn}/*"]
    condition {
      test     = "StringNotEqualsIfExists"
      variable = "s3:x-amz-server-side-encryption-aws-kms-key-id"
      values   = [aws_kms_key.this["data"].arn]
    }
  }
  statement {
    sid     = "DenyNonKmsEncryption"
    effect  = "Deny"
    actions = ["s3:PutObject"]
    principals {
      type        = "*"
      identifiers = ["*"]
    }
    resources = ["${aws_s3_bucket.objects.arn}/*"]
    condition {
      test     = "StringNotEqualsIfExists"
      variable = "s3:x-amz-server-side-encryption"
      values   = ["aws:kms"]
    }
  }
}

resource "aws_s3_bucket_policy" "objects" {
  bucket     = aws_s3_bucket.objects.id
  policy     = data.aws_iam_policy_document.objects_bucket.json
  depends_on = [aws_s3_bucket_public_access_block.objects]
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
