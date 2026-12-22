# What the plan promises, with AWS mocked: terraform -chdir=deploy/aws/module test

mock_provider "aws" {
  mock_data "aws_caller_identity" {
    defaults = { account_id = "111122223333" }
  }
  mock_data "aws_region" {
    defaults = { region = "eu-west-1" }
  }
  mock_data "aws_partition" {
    defaults = { partition = "aws" }
  }
  mock_data "aws_subnet" {
    defaults = { cidr_block = "10.0.1.0/24" }
  }
  mock_resource "aws_iam_role" {
    defaults = { arn = "arn:aws:iam::111122223333:role/mock" }
  }
  mock_resource "aws_s3_bucket" {
    defaults = { arn = "arn:aws:s3:::mock" }
  }
  mock_resource "aws_cloudwatch_log_group" {
    defaults = { arn = "arn:aws:logs:eu-west-1:111122223333:log-group:mock" }
  }
  mock_resource "aws_lb" {
    defaults = { arn = "arn:aws:elasticloadbalancing:eu-west-1:111122223333:loadbalancer/app/mock/1" }
  }
  mock_resource "aws_lb_target_group" {
    defaults = { arn = "arn:aws:elasticloadbalancing:eu-west-1:111122223333:targetgroup/mock/1" }
  }
  mock_resource "aws_ecs_task_definition" {
    defaults = { arn = "arn:aws:ecs:eu-west-1:111122223333:task-definition/mock:1" }
  }
  mock_resource "aws_ecs_cluster" {
    defaults = { arn = "arn:aws:ecs:eu-west-1:111122223333:cluster/mock" }
  }
}

variables {
  host_name                = "registry.example.com"
  certificate_arn          = "arn:aws:acm:eu-west-1:111122223333:certificate/1"
  vpc_id                   = "vpc-1"
  load_balancer_subnet_ids = ["subnet-1", "subnet-2"]
  private_subnet_ids       = ["subnet-3", "subnet-4"]
  allowed_cidrs            = ["10.0.0.0/8"]
  secret_arn               = "arn:aws:secretsmanager:eu-west-1:111122223333:secret:protostar-registry/registry-AbCdEf"
  database_password        = "not-a-secret"
}

run "defaults" {
  assert {
    condition = { for e in jsondecode(aws_ecs_task_definition.registry.container_definitions)[0].environment : e.name => e.value } == {
      PublicOrigin                    = "https://registry.example.com"
      SignIn__Providers               = "passkey"
      ObjectStore__Bucket             = "protostar-registry-111122223333-eu-west-1"
      ObjectStore__Region             = "eu-west-1"
      ObjectStore__CreateBucket       = "false"
      ObjectStore__ForcePathStyle     = "false"
      ForwardedHeaders__KnownNetworks = "10.0.1.0/24"
      ConnectionStrings__registrydb   = "Host=${aws_db_instance.registry.address};Port=5432;Database=registry;Username=registry;SSL Mode=VerifyFull;Root Certificate=/etc/ssl/rds/global-bundle.pem;GSS Encryption Mode=Disable"
    }
    error_message = "The task's environment is exactly these settings, none of them secret, with the database's certificate verified."
  }

  assert {
    condition     = toset([for s in jsondecode(aws_ecs_task_definition.registry.container_definitions)[0].secrets : s.name]) == toset(["PGPASSWORD", "OpenIddict__SigningCertificate__Base64", "OpenIddict__SigningCertificate__Password", "OpenIddict__EncryptionCertificate__Base64", "OpenIddict__EncryptionCertificate__Password"])
    error_message = "The password and the certificates come from Secrets Manager, and passkeys need nothing from GitHub."
  }

  assert {
    condition     = aws_lb_target_group.registry.health_check[0].path == "/alive"
    error_message = "The load balancer asks /alive, which needs neither a token nor the database."
  }

  assert {
    condition     = aws_lb.registry.internal && !aws_db_instance.registry.publicly_accessible
    error_message = "Nothing is on the internet unless the settings say so."
  }

  assert {
    condition     = aws_db_instance.registry.deletion_protection && !aws_db_instance.registry.skip_final_snapshot && !aws_db_instance.registry.delete_automated_backups && !aws_s3_bucket.sessions.force_destroy
    error_message = "A destroy must not be able to take the data with it."
  }

  assert {
    condition     = aws_db_instance.registry.password == null
    error_message = "The password goes to AWS through password_wo only, which Terraform keeps nowhere."
  }

  assert {
    condition     = flatten([for s in jsondecode(aws_iam_role_policy.task.policy).Statement : s.Action]) == ["s3:GetObject", "s3:PutObject", "s3:DeleteObject", "s3:ListBucket"]
    error_message = "The registry may do the four things docs/reference/settings.md names for its bucket, and nothing else."
  }

  assert {
    condition     = flatten([for s in jsondecode(aws_iam_role_policy.execution.policy).Statement : s.Action]) == ["secretsmanager:GetSecretValue", "logs:CreateLogStream", "logs:PutLogEvents"]
    error_message = "Starting a task takes the secret and the log only."
  }

  assert {
    condition     = aws_ecs_service.registry.desired_count == 1 && aws_ecs_service.registry.deployment_minimum_healthy_percent == 100
    error_message = "One task by default, and the old one stays until the new one is healthy."
  }
}

run "everything_optional" {
  variables {
    github_secret_arn        = "arn:aws:secretsmanager:eu-west-1:111122223333:secret:github-AbCdEf"
    kms_key_arn              = "arn:aws:kms:eu-west-1:111122223333:key/1"
    permissions_boundary_arn = "arn:aws:iam::111122223333:policy/boundary"
    image                    = "111122223333.dkr.ecr.eu-west-1.amazonaws.com/team/protostar-registry:v9.9.9"
  }

  assert {
    condition     = contains(jsondecode(aws_ecs_task_definition.registry.container_definitions)[0].environment, { name = "SignIn__Providers", value = "passkey,github" }) && length(jsondecode(aws_ecs_task_definition.registry.container_definitions)[0].secrets) == 7
    error_message = "GitHub is offered beside passkeys, with its two values from its own secret."
  }

  assert {
    condition     = aws_iam_role.task.permissions_boundary == var.permissions_boundary_arn && aws_iam_role.execution.permissions_boundary == var.permissions_boundary_arn
    error_message = "Both roles carry the boundary."
  }

  assert {
    condition     = aws_db_instance.registry.kms_key_id == var.kms_key_arn && one(one(aws_s3_bucket_server_side_encryption_configuration.sessions.rule).apply_server_side_encryption_by_default).kms_master_key_id == var.kms_key_arn
    error_message = "The database and the bucket use the key."
  }

  assert {
    condition     = contains([for s in jsondecode(aws_iam_role_policy.execution.policy).Statement : s.Resource], ["arn:aws:ecr:eu-west-1:111122223333:repository/team/protostar-registry"])
    error_message = "The image may be pulled from that ECR repository only."
  }
}

run "refuses_a_url_as_host_name" {
  command = plan
  variables {
    host_name = "https://registry.example.com"
  }
  expect_failures = [var.host_name]
}

run "refuses_no_allowed_range" {
  command = plan
  variables {
    allowed_cidrs = []
  }
  expect_failures = [var.allowed_cidrs]
}

run "refuses_a_key_alias" {
  command = plan
  variables {
    kms_key_arn = "alias/registry"
  }
  expect_failures = [var.kms_key_arn]
}
