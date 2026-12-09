output "alb_dns_name" {
  description = "Point public_hostname (CNAME/alias) here."
  value       = aws_lb.this.dns_name
}

output "nat_egress_ips" {
  description = "Public egress IPs (KSeF/OIDC calls originate here)."
  value       = module.network.nat_public_ips
}

output "ecr_repository_urls" {
  description = "Push release images here, tagged with release_image_tag."
  value       = { for k, r in aws_ecr_repository.this : k => r.repository_url }
}

output "ecs_cluster_name" {
  description = "ECS cluster."
  value       = aws_ecs_cluster.this.name
}

output "migrator_task_definitions" {
  description = "One-off task definition families run by the release pipeline (bootstrap once, migrate on every release)."
  value = {
    bootstrap_roles = module.svc["migrator-bootstrap"].task_definition_family
    migrate         = module.svc["migrator-migrate"].task_definition_family
  }
}

output "migrator_network" {
  description = "awsvpcConfiguration for `aws ecs run-task` of the migrator."
  value = {
    subnets         = module.network.private_subnet_ids
    security_groups = [aws_security_group.this["migrator"].id]
  }
}

output "rds_endpoint" {
  description = "PostgreSQL host for the connection strings stored in Secrets Manager."
  value       = aws_db_instance.this.address
}

output "rds_master_secret_arn" {
  description = "RDS-managed master credential secret (used only by bootstrap-roles)."
  value       = aws_db_instance.this.master_user_secret[0].secret_arn
}

output "secret_arns" {
  description = "Secrets Manager entries to populate out of band (ARNs only; values are never managed by Terraform)."
  value       = local.s
}

output "alarm_topic_arn" {
  description = "SNS topic receiving alarms and budget notifications."
  value       = local.alarm_topic
}
