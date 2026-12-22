data "aws_caller_identity" "current" {}
data "aws_partition" "current" {}
data "aws_region" "current" {}

locals {
  port        = 8080
  backup_days = 7

  # Everything here is public: docs/reference/settings.md explains each setting. What is secret is in local.secrets.
  environment = {
    PublicOrigin          = "https://${var.host_name}"
    "SignIn__Providers"   = var.github_secret_arn == null ? "passkey" : "passkey,github"
    "ObjectStore__Bucket" = aws_s3_bucket.sessions.bucket
    "ObjectStore__Region" = data.aws_region.current.region
    # No keys and no service URL: AWS S3 with the task's role. The bucket is Terraform's.
    "ObjectStore__CreateBucket"   = "false"
    "ObjectStore__ForcePathStyle" = "false"
    # The load balancer's addresses change, so its subnets are trusted. Only it can reach the tasks (network.tf).
    "ForwardedHeaders__KnownNetworks" = join(",", sort(distinct([for subnet in data.aws_subnet.load_balancer : subnet.cidr_block])))
    # The password is not here: Npgsql takes it from PGPASSWORD when the connection string has none.
    "ConnectionStrings__registrydb" = join(";", [
      "Host=${aws_db_instance.registry.address}",
      "Port=5432",
      "Database=registry",
      "Username=registry",
      "SSL Mode=VerifyFull",
      "Root Certificate=/etc/ssl/rds/global-bundle.pem",
      "GSS Encryption Mode=Disable",
    ])
  }

  secrets = merge(
    {
      PGPASSWORD                                    = "${var.secret_arn}:database_password::"
      "OpenIddict__SigningCertificate__Base64"      = "${var.secret_arn}:signing_pfx::"
      "OpenIddict__SigningCertificate__Password"    = "${var.secret_arn}:signing_password::"
      "OpenIddict__EncryptionCertificate__Base64"   = "${var.secret_arn}:encryption_pfx::"
      "OpenIddict__EncryptionCertificate__Password" = "${var.secret_arn}:encryption_password::"
    },
    var.github_secret_arn == null ? {} : {
      "GitHub__ClientId"     = "${var.github_secret_arn}:client_id::"
      "GitHub__ClientSecret" = "${var.github_secret_arn}:client_secret::"
    },
  )
}

resource "aws_cloudwatch_log_group" "registry" {
  name              = "/ecs/${var.name}"
  retention_in_days = 30
}

resource "aws_ecs_cluster" "registry" {
  name = var.name
}

resource "aws_ecs_task_definition" "registry" {
  family                   = var.name
  requires_compatibilities = ["FARGATE"]
  network_mode             = "awsvpc"
  cpu                      = 512
  memory                   = 1024
  execution_role_arn       = aws_iam_role.execution.arn
  task_role_arn            = aws_iam_role.task.arn

  runtime_platform {
    operating_system_family = "LINUX"
    cpu_architecture        = "X86_64"
  }

  container_definitions = jsonencode([{
    name         = "registry"
    image        = var.image
    essential    = true
    portMappings = [{ containerPort = local.port, hostPort = local.port, protocol = "tcp" }]
    environment  = [for name, value in local.environment : { name = name, value = value }]
    secrets      = [for name, source in local.secrets : { name = name, valueFrom = source }]
    logConfiguration = {
      logDriver = "awslogs"
      options = {
        awslogs-group         = aws_cloudwatch_log_group.registry.name
        awslogs-region        = data.aws_region.current.region
        awslogs-stream-prefix = "registry"
      }
    }
  }])
}

resource "aws_ecs_service" "registry" {
  name            = var.name
  cluster         = aws_ecs_cluster.registry.arn
  task_definition = aws_ecs_task_definition.registry.arn
  desired_count   = var.task_count
  launch_type     = "FARGATE"
  propagate_tags  = "SERVICE"

  # Room for a release's database migration, which runs before the registry answers.
  health_check_grace_period_seconds = 300

  # The old task serves until the new one is healthy, and stays if it never is.
  deployment_minimum_healthy_percent = 100
  deployment_maximum_percent         = 200

  deployment_circuit_breaker {
    enable   = true
    rollback = true
  }

  network_configuration {
    subnets          = var.private_subnet_ids
    security_groups  = [aws_security_group.registry.id]
    assign_public_ip = false
  }

  load_balancer {
    target_group_arn = aws_lb_target_group.registry.arn
    container_name   = "registry"
    container_port   = local.port
  }

  # What a task needs in its first minute but does not refer to.
  depends_on = [
    aws_lb_listener.https,
    aws_iam_role_policy.execution,
    aws_iam_role_policy.task,
    aws_vpc_security_group_egress_rule.registry_https,
    aws_vpc_security_group_egress_rule.registry_to_database,
    aws_vpc_security_group_ingress_rule.database_from_registry,
    aws_vpc_security_group_ingress_rule.registry_from_load_balancer,
    aws_vpc_security_group_egress_rule.load_balancer_to_registry,
    aws_s3_bucket_policy.sessions,
    aws_s3_bucket_server_side_encryption_configuration.sessions,
  ]
}
