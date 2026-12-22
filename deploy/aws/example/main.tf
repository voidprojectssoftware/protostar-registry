# A complete registry. Copy terraform.tfvars.example to terraform.tfvars, fill it in, and run ../setup.sh.
#
# To keep this in a repository of your own, copy this folder there and change the module's source to
#   git::https://github.com/voidprojectssoftware/protostar-registry.git//deploy/aws/module?ref=vX.Y.Z
# then run setup.sh with --dir and the folder.

terraform {
  required_version = ">= 1.11"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.0"
    }
  }

  # Without this, Terraform writes its state to a file in this folder. It holds no secret, but whoever changes the registry
  # later needs it. Name a bucket you already have:
  #
  # backend "s3" {
  #   bucket       = "my-terraform-state"
  #   key          = "protostar-registry/terraform.tfstate"
  #   region       = "us-east-1"
  #   use_lockfile = true
  # }
}

provider "aws" {
  region = var.region

  default_tags {
    tags = var.tags
  }
}

# setup.sh makes this secret before Terraform runs. The data source reads its ARN only; the ephemeral resource reads the value,
# and Terraform keeps that in neither state nor plan.
data "aws_secretsmanager_secret" "registry" {
  name = "${var.name}/registry"
}

ephemeral "aws_secretsmanager_secret_version" "registry" {
  secret_id = data.aws_secretsmanager_secret.registry.arn
}

module "registry" {
  source = "../module"

  name                     = var.name
  host_name                = var.host_name
  certificate_arn          = var.certificate_arn
  vpc_id                   = var.vpc_id
  load_balancer_subnet_ids = var.load_balancer_subnet_ids
  private_subnet_ids       = var.private_subnet_ids
  internal                 = var.internal
  allowed_cidrs            = var.allowed_cidrs
  image                    = var.image
  secret_arn               = data.aws_secretsmanager_secret.registry.arn
  database_password        = jsondecode(ephemeral.aws_secretsmanager_secret_version.registry.secret_string).database_password
  github_secret_arn        = var.github_secret_arn
  kms_key_arn              = var.kms_key_arn
  permissions_boundary_arn = var.permissions_boundary_arn
  task_count               = var.task_count
  database_instance_class  = var.database_instance_class
}

# setup.sh reads this.
output "registry" {
  value = module.registry
}
