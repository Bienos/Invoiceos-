# External anchor of the per-tenant audit hash chain (threat model G-4; src/Infrastructure/Audit/AuditAnchoring.cs).
#
# The worker writes each tenant's verified chain head as one small JSON object under audit-anchors/ with If-None-Match: * and a
# COMPLIANCE-mode retention (Platform__AuditAnchorRetentionDays). Object Lock in COMPLIANCE mode cannot be shortened or removed by
# anyone, including the account root, until the retention ends, so a database superuser who rewrites history cannot also rewrite
# the anchors. `dotnet InvoiceOS.Worker.dll --verify-audit-anchors` compares them with the chain (runbook §3).
# The retention period is irreversible per object: it has no default and must be decided with legal counsel.

resource "aws_s3_bucket" "audit_anchors" {
  bucket_prefix       = "${local.name}-audit-anchors-"
  object_lock_enabled = true
  force_destroy       = false

  tags = { Name = "${local.name}-audit-anchors" }

  lifecycle {
    prevent_destroy = true
  }
}

resource "aws_s3_bucket_versioning" "audit_anchors" {
  bucket = aws_s3_bucket.audit_anchors.id
  versioning_configuration {
    status = "Enabled"
  }
}

# Default retention also covers any object written without explicit lock headers.
resource "aws_s3_bucket_object_lock_configuration" "audit_anchors" {
  bucket = aws_s3_bucket.audit_anchors.id
  rule {
    default_retention {
      mode = "COMPLIANCE"
      days = var.audit_anchor_retention_days
    }
  }
  depends_on = [aws_s3_bucket_versioning.audit_anchors]
}

resource "aws_s3_bucket_public_access_block" "audit_anchors" {
  bucket                  = aws_s3_bucket.audit_anchors.id
  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_ownership_controls" "audit_anchors" {
  bucket = aws_s3_bucket.audit_anchors.id
  rule {
    object_ownership = "BucketOwnerEnforced"
  }
}

resource "aws_s3_bucket_server_side_encryption_configuration" "audit_anchors" {
  bucket = aws_s3_bucket.audit_anchors.id
  rule {
    apply_server_side_encryption_by_default {
      sse_algorithm     = "aws:kms"
      kms_master_key_id = aws_kms_key.this["data"].arn
    }
    bucket_key_enabled = true
  }
}

data "aws_iam_policy_document" "audit_anchors_bucket" {
  statement {
    sid     = "DenyInsecureTransport"
    effect  = "Deny"
    actions = ["s3:*"]
    principals {
      type        = "*"
      identifiers = ["*"]
    }
    resources = [aws_s3_bucket.audit_anchors.arn, "${aws_s3_bucket.audit_anchors.arn}/*"]
    condition {
      test     = "Bool"
      variable = "aws:SecureTransport"
      values   = ["false"]
    }
  }
  # Belt and braces next to COMPLIANCE retention: nobody deletes anchors or weakens the lock configuration through IAM.
  statement {
    sid    = "DenyAnchorDeletionAndLockChanges"
    effect = "Deny"
    actions = [
      "s3:DeleteObject", "s3:DeleteObjectVersion", "s3:BypassGovernanceRetention",
      "s3:PutBucketObjectLockConfiguration", "s3:PutBucketVersioning", "s3:PutLifecycleConfiguration",
    ]
    principals {
      type        = "*"
      identifiers = ["*"]
    }
    resources = [aws_s3_bucket.audit_anchors.arn, "${aws_s3_bucket.audit_anchors.arn}/*"]
  }
}

resource "aws_s3_bucket_policy" "audit_anchors" {
  bucket     = aws_s3_bucket.audit_anchors.id
  policy     = data.aws_iam_policy_document.audit_anchors_bucket.json
  depends_on = [aws_s3_bucket_public_access_block.audit_anchors, aws_s3_bucket_object_lock_configuration.audit_anchors]
}

# Worker task role: the object-store/KMS permissions shared with the API, deleting blobs (tenant erasure, export expiry, key
# re-encryption replacing a blob), and write-once access to anchors (no delete there).
data "aws_iam_policy_document" "worker_runtime" {
  source_policy_documents = [data.aws_iam_policy_document.objects_runtime.json]

  statement {
    sid       = "ObjectsDelete"
    actions   = ["s3:DeleteObject"]
    resources = ["${aws_s3_bucket.objects.arn}/${local.object_prefix}/*"]
  }

  statement {
    sid       = "AuditAnchorWriteOnceAndRead"
    actions   = ["s3:PutObject", "s3:PutObjectRetention", "s3:GetObject", "s3:GetObjectRetention"]
    resources = ["${aws_s3_bucket.audit_anchors.arn}/audit-anchors/*"]
  }
  statement {
    sid       = "AuditAnchorList"
    actions   = ["s3:ListBucket"]
    resources = [aws_s3_bucket.audit_anchors.arn]
    condition {
      test     = "StringLike"
      variable = "s3:prefix"
      values   = ["audit-anchors/*"]
    }
  }
  statement {
    sid       = "AuditAnchorSseKms"
    actions   = ["kms:GenerateDataKey", "kms:Decrypt"]
    resources = [aws_kms_key.this["data"].arn]
    condition {
      test     = "StringEquals"
      variable = "kms:ViaService"
      values   = ["s3.${var.region}.amazonaws.com"]
    }
  }
}

# Alert on a chain that no longer verifies or an anchor write that failed (worker EventId 4200 "AuditChainBroken").
resource "aws_cloudwatch_log_metric_filter" "audit_anchor_problem" {
  name           = "${local.name}-audit-anchor-problem"
  log_group_name = module.svc["worker"].log_group_name
  pattern        = "{ $.EventId = 4200 }"
  metric_transformation {
    name          = "AuditAnchorProblems"
    namespace     = local.job_metrics_namespace
    value         = "1"
    default_value = "0"
    unit          = "Count"
  }
}

resource "aws_cloudwatch_metric_alarm" "audit_anchor_problem" {
  alarm_name          = "${local.name}-audit-anchor-problem"
  alarm_description   = "The audit chain of a tenant does not verify or its head could not be anchored: see runbook \"Audit chain\"."
  namespace           = local.job_metrics_namespace
  metric_name         = "AuditAnchorProblems"
  statistic           = "Sum"
  period              = 300
  evaluation_periods  = 1
  threshold           = 0
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}
