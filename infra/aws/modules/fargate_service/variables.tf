variable "name_prefix" {
  description = "Resource name prefix (project-environment)."
  type        = string
}

variable "service_key" {
  description = "Process name: api, worker, gateway-read, gateway-write, migrator-migrate, migrator-bootstrap."
  type        = string
}

variable "account_id" {
  description = "AWS account id."
  type        = string
}

variable "region" {
  description = "AWS region."
  type        = string
}

variable "cluster_arn" {
  description = "ECS cluster."
  type        = string
}

variable "image" {
  description = "Image reference (repository URL and immutable tag)."
  type        = string
}

variable "ecr_repository_arn" {
  description = "Repository the execution role may pull from."
  type        = string
}

variable "cpu" {
  description = "Task CPU units."
  type        = number
}

variable "memory" {
  description = "Task memory (MiB)."
  type        = number
}

variable "cpu_architecture" {
  description = "X86_64 or ARM64."
  type        = string
}

variable "command" {
  description = "Container command override (null = image entrypoint only)."
  type        = list(string)
  default     = null
}

variable "health_check_command" {
  description = "Container health check command in ECS form, e.g. [\"CMD\", \"dotnet\", \"X.dll\", \"--healthcheck\"] (null = none)."
  type        = list(string)
  default     = null
}

variable "container_port" {
  description = "HTTP port (null for processes without a listener)."
  type        = number
  default     = null
}

variable "environment" {
  description = "Plain (non-secret) environment variables."
  type        = map(string)
  default     = {}
}

variable "secrets" {
  description = "Environment variable name → Secrets Manager valueFrom (ARN, optionally with :json-key:: suffix)."
  type        = map(string)
  default     = {}
}

variable "secret_arns" {
  description = "Secret ARNs the execution role may read (exactly those referenced in secrets)."
  type        = list(string)
  default     = []
}

variable "secrets_kms_key_arns" {
  description = "CMKs protecting those secrets (kms:Decrypt via Secrets Manager only)."
  type        = list(string)
  default     = []
}

variable "logs_kms_key_arn" {
  description = "CMK of the log group."
  type        = string
}

variable "log_retention_days" {
  description = "Log retention."
  type        = number
}

variable "task_policy_json" {
  description = "Runtime IAM policy of the task role (used when attach_task_policy is true)."
  type        = string
  default     = null
}

variable "attach_task_policy" {
  description = "Attach task_policy_json to the task role (a plan-time constant; the policy JSON itself may be unknown until apply)."
  type        = bool
  default     = false
}

variable "efs" {
  description = "Encrypted object store mount (EFS access point), or null."
  type = object({
    file_system_id  = string
    access_point_id = string
    container_path  = string
  })
  default = null
}

variable "desired_count" {
  description = "Number of tasks of the ECS service; null = task definition only (one-off tasks such as the migrator)."
  type        = number
  default     = null
}

variable "subnet_ids" {
  description = "Private subnets for the service."
  type        = list(string)
  default     = []
}

variable "security_group_id" {
  description = "Security group of this process."
  type        = string
}

variable "target_group_arn" {
  description = "ALB target group (api only)."
  type        = string
  default     = null
}

variable "service_registry_arn" {
  description = "Cloud Map service for private DNS (gateways)."
  type        = string
  default     = null
}
