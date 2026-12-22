# terraform.tfvars.example explains these. A null takes the module's default (../module/variables.tf).

variable "region" {
  type = string
}

variable "host_name" {
  type = string
}

variable "certificate_arn" {
  type = string
}

variable "vpc_id" {
  type = string
}

variable "load_balancer_subnet_ids" {
  type = list(string)
}

variable "private_subnet_ids" {
  type = list(string)
}

variable "allowed_cidrs" {
  type = list(string)
}

variable "internal" {
  type    = bool
  default = true
}

variable "name" {
  type    = string
  default = "protostar-registry"
}

variable "tags" {
  type    = map(string)
  default = {}
}

variable "kms_key_arn" {
  type    = string
  default = null
}

variable "permissions_boundary_arn" {
  type    = string
  default = null
}

variable "github_secret_arn" {
  type    = string
  default = null
}

variable "image" {
  type    = string
  default = null
}

variable "task_count" {
  type    = number
  default = null
}

variable "database_instance_class" {
  type    = string
  default = null
}
