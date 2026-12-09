variable "name" {
  description = "Name prefix."
  type        = string
}

variable "account_id" {
  description = "AWS account id (endpoint policies, flow-log trust condition)."
  type        = string
}

variable "region" {
  description = "AWS region."
  type        = string
}

variable "vpc_cidr" {
  description = "VPC CIDR."
  type        = string
}

variable "azs" {
  description = "Availability zones to use (2-3)."
  type        = list(string)
}

variable "single_nat_gateway" {
  description = "One NAT gateway for all AZs."
  type        = bool
}

variable "logs_kms_key_arn" {
  description = "CMK for the flow-log log group."
  type        = string
}

variable "log_retention_days" {
  description = "Flow-log retention."
  type        = number
}
