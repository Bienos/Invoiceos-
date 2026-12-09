# Alarms → SNS. Either an existing topic (alarm_sns_topic_arn) or a KMS-encrypted topic created here.
# Job/queue backlog: the worker logs a JSON "JobBacklog" line (EventId 4100) every scheduler tick; metric filters below turn it
# into metrics. Worker liveness: container health check on the loop heartbeat (ecs.tf).

resource "aws_sns_topic" "alarms" {
  count             = var.alarm_sns_topic_arn == null ? 1 : 0
  name              = "${local.name}-alarms"
  kms_master_key_id = aws_kms_key.this["data"].arn
}

data "aws_iam_policy_document" "alarms_topic" {
  count = var.alarm_sns_topic_arn == null ? 1 : 0
  statement {
    sid       = "AwsServicesOfThisAccountMayPublish"
    actions   = ["sns:Publish"]
    resources = [aws_sns_topic.alarms[0].arn]
    principals {
      type        = "Service"
      identifiers = ["cloudwatch.amazonaws.com", "events.amazonaws.com", "budgets.amazonaws.com"]
    }
    condition {
      test     = "StringEquals"
      variable = "aws:SourceAccount"
      values   = [local.account_id]
    }
  }
}

resource "aws_sns_topic_policy" "alarms" {
  count  = var.alarm_sns_topic_arn == null ? 1 : 0
  arn    = aws_sns_topic.alarms[0].arn
  policy = data.aws_iam_policy_document.alarms_topic[0].json
}

locals {
  alarm_topic = coalesce(var.alarm_sns_topic_arn, try(aws_sns_topic.alarms[0].arn, null))
  ecs_services = {
    for k, v in var.services : k => v if contains(["api", "worker", "gateway-read", "gateway-write"], k)
  }
}

# ---------------------------------------------------------------------------------------------------------------------
# ALB
# ---------------------------------------------------------------------------------------------------------------------
resource "aws_cloudwatch_metric_alarm" "alb_elb_5xx" {
  alarm_name          = "${local.name}-alb-elb-5xx"
  alarm_description   = "Load balancer generated 5xx (no healthy target, target connection errors)."
  namespace           = "AWS/ApplicationELB"
  metric_name         = "HTTPCode_ELB_5XX_Count"
  dimensions          = { LoadBalancer = aws_lb.this.arn_suffix }
  statistic           = "Sum"
  period              = 300
  evaluation_periods  = 1
  threshold           = 10
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

resource "aws_cloudwatch_metric_alarm" "alb_target_5xx" {
  alarm_name          = "${local.name}-api-5xx"
  alarm_description   = "API returned 5xx responses."
  namespace           = "AWS/ApplicationELB"
  metric_name         = "HTTPCode_Target_5XX_Count"
  dimensions          = { LoadBalancer = aws_lb.this.arn_suffix, TargetGroup = aws_lb_target_group.api.arn_suffix }
  statistic           = "Sum"
  period              = 300
  evaluation_periods  = 1
  threshold           = 10
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

resource "aws_cloudwatch_metric_alarm" "alb_latency_p95" {
  alarm_name          = "${local.name}-api-latency-p95"
  alarm_description   = "API target response time p95 above ${var.alarm_latency_p95_seconds * 1000} ms for 5 consecutive minutes."
  namespace           = "AWS/ApplicationELB"
  metric_name         = "TargetResponseTime"
  dimensions          = { LoadBalancer = aws_lb.this.arn_suffix, TargetGroup = aws_lb_target_group.api.arn_suffix }
  extended_statistic  = "p95"
  period              = 60
  evaluation_periods  = 5
  datapoints_to_alarm = 5
  threshold           = var.alarm_latency_p95_seconds
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

resource "aws_cloudwatch_metric_alarm" "alb_unhealthy" {
  alarm_name          = "${local.name}-api-unhealthy-targets"
  alarm_description   = "At least one API task fails /health/ready (database unreachable or task unhealthy)."
  namespace           = "AWS/ApplicationELB"
  metric_name         = "UnHealthyHostCount"
  dimensions          = { LoadBalancer = aws_lb.this.arn_suffix, TargetGroup = aws_lb_target_group.api.arn_suffix }
  statistic           = "Maximum"
  period              = 60
  evaluation_periods  = 3
  threshold           = 0
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

# ---------------------------------------------------------------------------------------------------------------------
# RDS
# ---------------------------------------------------------------------------------------------------------------------
resource "aws_cloudwatch_metric_alarm" "rds_cpu" {
  alarm_name          = "${local.name}-rds-cpu"
  namespace           = "AWS/RDS"
  metric_name         = "CPUUtilization"
  dimensions          = { DBInstanceIdentifier = aws_db_instance.this.identifier }
  statistic           = "Average"
  period              = 300
  evaluation_periods  = 3
  threshold           = var.db_cpu_alarm_percent
  comparison_operator = "GreaterThanThreshold"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

resource "aws_cloudwatch_metric_alarm" "rds_free_storage" {
  alarm_name          = "${local.name}-rds-free-storage"
  namespace           = "AWS/RDS"
  metric_name         = "FreeStorageSpace"
  dimensions          = { DBInstanceIdentifier = aws_db_instance.this.identifier }
  statistic           = "Minimum"
  period              = 300
  evaluation_periods  = 1
  threshold           = var.db_free_storage_alarm_bytes
  comparison_operator = "LessThanThreshold"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

resource "aws_cloudwatch_metric_alarm" "rds_connections" {
  alarm_name          = "${local.name}-rds-connections"
  namespace           = "AWS/RDS"
  metric_name         = "DatabaseConnections"
  dimensions          = { DBInstanceIdentifier = aws_db_instance.this.identifier }
  statistic           = "Maximum"
  period              = 300
  evaluation_periods  = 2
  threshold           = var.db_connections_alarm_threshold
  comparison_operator = "GreaterThanThreshold"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

# ---------------------------------------------------------------------------------------------------------------------
# ECS: running task deficit per service (Container Insights) and unexpected task stops (restarts)
# ---------------------------------------------------------------------------------------------------------------------
resource "aws_cloudwatch_metric_alarm" "ecs_running_tasks" {
  for_each            = local.ecs_services
  alarm_name          = "${local.name}-${each.key}-running-tasks"
  alarm_description   = "${each.key}: fewer running tasks than desired (${each.value.desired_count}) for 5 minutes."
  namespace           = "ECS/ContainerInsights"
  metric_name         = "RunningTaskCount"
  dimensions          = { ClusterName = aws_ecs_cluster.this.name, ServiceName = module.svc[each.key].service_name }
  statistic           = "Minimum"
  period              = 60
  evaluation_periods  = 5
  threshold           = each.value.desired_count
  comparison_operator = "LessThanThreshold"
  treat_missing_data  = "breaching"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

# Every task that stops because its essential container exited or failed to start (crash/restart loop) is reported.
resource "aws_cloudwatch_event_rule" "ecs_task_stopped" {
  name        = "${local.name}-ecs-task-stopped"
  description = "InvoiceOS task crashed or failed to start"
  event_pattern = jsonencode({
    source      = ["aws.ecs"]
    detail-type = ["ECS Task State Change"]
    detail = {
      clusterArn = [aws_ecs_cluster.this.arn]
      lastStatus = ["STOPPED"]
      stopCode   = ["EssentialContainerExited", "TaskFailedToStart"]
    }
  })
}

resource "aws_cloudwatch_event_target" "ecs_task_stopped" {
  rule = aws_cloudwatch_event_rule.ecs_task_stopped.name
  arn  = local.alarm_topic
  input_transformer {
    input_paths = {
      group  = "$.detail.group"
      code   = "$.detail.stopCode"
      reason = "$.detail.stoppedReason"
      task   = "$.detail.taskArn"
    }
    input_template = "\"InvoiceOS task stopped: <group> <code> (<reason>) <task>\""
  }
}

# ---------------------------------------------------------------------------------------------------------------------
# Job queue (worker log metric filters on the EventId 4100 "JobBacklog" line; verified shape in docs/operations/runbooks.md)
# ---------------------------------------------------------------------------------------------------------------------
locals {
  job_metrics_namespace = "InvoiceOS/${local.name}"
}

resource "aws_cloudwatch_log_metric_filter" "job_oldest_ready" {
  name           = "${local.name}-job-oldest-ready-seconds"
  log_group_name = module.svc["worker"].log_group_name
  pattern        = "{ $.EventId = 4100 }"
  metric_transformation {
    name      = "JobOldestReadySeconds"
    namespace = local.job_metrics_namespace
    value     = "$.State.OldestReadySeconds"
    unit      = "Seconds"
  }
}

resource "aws_cloudwatch_log_metric_filter" "job_dead" {
  name           = "${local.name}-job-dead-24h"
  log_group_name = module.svc["worker"].log_group_name
  pattern        = "{ $.EventId = 4100 }"
  metric_transformation {
    name      = "JobDead24h"
    namespace = local.job_metrics_namespace
    value     = "$.State.Dead24h"
    unit      = "Count"
  }
}

# Missing data is breaching: no backlog line for 15 minutes means the worker scheduler is not running.
resource "aws_cloudwatch_metric_alarm" "job_backlog_age" {
  alarm_name          = "${local.name}-job-backlog-age"
  alarm_description   = "Oldest runnable job waited more than ${var.job_backlog_alarm_seconds} s, or the worker stopped reporting."
  namespace           = local.job_metrics_namespace
  metric_name         = "JobOldestReadySeconds"
  statistic           = "Maximum"
  period              = 300
  evaluation_periods  = 3
  threshold           = var.job_backlog_alarm_seconds
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "breaching"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}

resource "aws_cloudwatch_metric_alarm" "job_dead" {
  alarm_name          = "${local.name}-job-dead"
  alarm_description   = "At least one job exhausted its attempts in the last 24 h (status DEAD): see runbook \"Dead jobs\"."
  namespace           = local.job_metrics_namespace
  metric_name         = "JobDead24h"
  statistic           = "Maximum"
  period              = 300
  evaluation_periods  = 1
  threshold           = 0
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [local.alarm_topic]
  ok_actions          = [local.alarm_topic]
}
