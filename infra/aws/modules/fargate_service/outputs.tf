output "task_definition_arn" {
  description = "Task definition ARN (revisioned)."
  value       = aws_ecs_task_definition.this.arn
}

output "task_definition_family" {
  description = "Task definition family (the release pipeline runs one-off tasks by family)."
  value       = aws_ecs_task_definition.this.family
}

output "task_role_arn" {
  description = "Runtime role."
  value       = aws_iam_role.task.arn
}

output "execution_role_arn" {
  description = "Execution role."
  value       = aws_iam_role.execution.arn
}

output "service_name" {
  description = "ECS service name, or null for task-only processes."
  value       = try(aws_ecs_service.this[0].name, null)
}

output "log_group_name" {
  description = "CloudWatch log group."
  value       = aws_cloudwatch_log_group.this.name
}
