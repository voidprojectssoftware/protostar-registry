output "url" {
  description = "Where the registry is, once host_name points at the load balancer."
  value       = "https://${var.host_name}"
}

output "load_balancer_dns_name" {
  description = "What host_name has to point at: a CNAME, or an alias record in Route 53."
  value       = aws_lb.registry.dns_name
}

output "load_balancer_zone_id" {
  description = "The load balancer's hosted zone, for a Route 53 alias record."
  value       = aws_lb.registry.zone_id
}

output "bucket" {
  description = "The bucket that holds session content."
  value       = aws_s3_bucket.sessions.bucket
}

output "database_identifier" {
  description = "The RDS instance."
  value       = aws_db_instance.registry.identifier
}

output "log_group" {
  description = "The registry's log in CloudWatch."
  value       = aws_cloudwatch_log_group.registry.name
}

output "cluster" {
  description = "The ECS cluster."
  value       = aws_ecs_cluster.registry.name
}

output "service" {
  description = "The ECS service."
  value       = aws_ecs_service.registry.name
}

output "task_definition_arn" {
  description = "The task definition the service should run."
  value       = aws_ecs_task_definition.registry.arn
}

output "task_subnet_ids" {
  description = "Where a one-off task such as create-invite runs."
  value       = var.private_subnet_ids
}

output "task_security_group_id" {
  description = "The security group of a one-off task such as create-invite."
  value       = aws_security_group.registry.id
}
