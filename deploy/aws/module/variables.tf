variable "name" {
  description = "Prefix for the name of everything this creates. Changing it later makes a second, empty registry."
  type        = string
  default     = "protostar-registry"
  nullable    = false

  validation {
    condition     = can(regex("^[a-z]([a-z0-9]|-[a-z0-9]){1,19}$", var.name))
    error_message = "name takes 2 to 20 lower case letters, digits and single hyphens, starts with a letter and does not end with a hyphen."
  }
}

variable "host_name" {
  description = "The name people reach the registry at, without https://. Passkeys belong to it for good."
  type        = string

  validation {
    condition     = can(regex("^([a-z0-9]([a-z0-9-]*[a-z0-9])?\\.)+[a-z][a-z0-9-]*[a-z0-9]$", var.host_name))
    error_message = "host_name is a full DNS name in lower case, such as registry.example.com, with no https://, port or path."
  }
}

variable "certificate_arn" {
  description = "ARN of an issued ACM certificate for host_name, in the same region."
  type        = string
}

variable "vpc_id" {
  description = "The existing VPC to run in."
  type        = string
}

variable "load_balancer_subnet_ids" {
  description = "Subnets for the load balancer, in at least two availability zones. Public subnets when internal is false."
  type        = list(string)
}

variable "private_subnet_ids" {
  description = "Subnets for the registry and its database, in at least two availability zones, with a route out through a NAT gateway or similar."
  type        = list(string)
}

variable "internal" {
  description = "true: reachable only from networks connected to the VPC. false: the load balancer has public addresses."
  type        = bool
  default     = true
  nullable    = false
}

variable "allowed_cidrs" {
  description = "IPv4 ranges that may open the registry. 0.0.0.0/0 is everybody who can reach the load balancer."
  type        = list(string)

  validation {
    condition     = length(var.allowed_cidrs) > 0 && alltrue([for cidr in var.allowed_cidrs : can(cidrnetmask(cidr))])
    error_message = "allowed_cidrs needs at least one IPv4 range such as 10.0.0.0/8."
  }
}

variable "image" {
  description = "The registry image, v0.24.0 or newer: earlier ones do not have the authorities that Amazon RDS certificates are verified with."
  type        = string
  default     = "ghcr.io/voidprojectssoftware/protostar-registry:v0.24.0" # x-release-please-version
  nullable    = false
}

variable "secret_arn" {
  description = "ARN of the Secrets Manager secret that setup.sh makes: a JSON object with database_password and the two token certificates."
  type        = string
}

variable "database_password" {
  description = "The secret's database_password. Ephemeral, so it is in neither state nor plan."
  type        = string
  ephemeral   = true
  sensitive   = true
}

variable "github_secret_arn" {
  description = "To offer GitHub sign-in beside passkeys: ARN of a Secrets Manager secret holding {\"client_id\": \"...\", \"client_secret\": \"...\"}."
  type        = string
  default     = null
}

variable "kms_key_arn" {
  description = "Your own KMS key for the database, the bucket and the secrets. Unset, each uses its AWS managed encryption."
  type        = string
  default     = null

  validation {
    condition     = var.kms_key_arn == null || can(regex("^arn:[a-z-]+:kms:[^:]+:[0-9]+:key/", var.kms_key_arn))
    error_message = "kms_key_arn takes the ARN of a key (arn:aws:kms:REGION:ACCOUNT:key/ID), not an alias or an id."
  }
}

variable "permissions_boundary_arn" {
  description = "Permissions boundary for the two IAM roles, if your account requires one."
  type        = string
  default     = null
}

variable "task_count" {
  description = "How many copies of the registry run."
  type        = number
  default     = 1
  nullable    = false

  validation {
    condition     = var.task_count >= 1
    error_message = "task_count is at least 1."
  }
}

variable "database_instance_class" {
  description = "Size of the RDS instance."
  type        = string
  default     = "db.t4g.small"
  nullable    = false
}
