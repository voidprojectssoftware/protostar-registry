---
sidebar_position: 7
title: The AWS module and setup.sh
---

# The AWS module and `setup.sh`

What [`deploy/aws`](https://github.com/voidprojectssoftware/protostar-registry/tree/main/deploy/aws) takes, gives and creates. To use it, follow
[How to run a registry in your company's AWS account](../self-hosting/aws/index.md).

It has three parts: a Terraform module (`module/`), a configuration that uses it (`example/`), and `setup.sh`, which runs the two. It needs Terraform 1.11 or newer and version 6 of
the AWS provider.

## Settings

These go in `terraform.tfvars`. "Required" ones have no default. A change takes effect at the next `./setup.sh`.

- **`region`**, required<br/>The AWS region. Belongs to `example/`, not to the module. A change is refused, because it would delete the database.
- **`host_name`**, required<br/>The name people reach the registry at: a full DNS name in lower case, with no `https://`, port or path. Passkeys belong to it.
- **`certificate_arn`**, required<br/>An issued AWS Certificate Manager certificate for `host_name`, in the same region.
- **`vpc_id`**, required<br/>The existing VPC.
- **`load_balancer_subnet_ids`**, required<br/>Subnets for the load balancer, in at least two availability zones. Public ones when `internal` is `false`.
- **`private_subnet_ids`**, required<br/>Subnets for the registry and its database, in at least two availability zones, with a route out.
- **`allowed_cidrs`**, required<br/>IPv4 ranges that may connect to the load balancer. At least one.
- **`internal`**, default `true`<br/>`true`: the load balancer has private addresses only. `false`: it has public ones.
- **`name`**, default `protostar-registry`<br/>The start of every name. 2 to 20 lower case letters and digits, starting with a letter, with single hyphens between them. A change is refused, because it would delete the database.
- **`tags`**, default none<br/>Tags on everything, the secret included when `setup.sh` makes it. Belongs to `example/`, not to the module.
- **`image`**, default the release the module came with<br/>The registry's image, v0.24.0 or newer, for `linux/amd64`. For a private ECR repository, the permission to pull from it is added.
- **`kms_key_arn`**, unset by default<br/>Your KMS key for the database, the bucket and the secret: the ARN of a key, not of an alias. Unset, each uses AWS's own encryption. A change is refused once the database exists.
- **`permissions_boundary_arn`**, unset by default<br/>A permissions boundary for the two IAM roles.
- **`github_secret_arn`**, unset by default<br/>A Secrets Manager secret with `{"client_id": "...", "client_secret": "..."}`. Set, GitHub is offered beside passkeys.
- **`task_count`**, default `1`<br/>How many copies of the registry run. At least 1.
- **`database_instance_class`**, default `db.t4g.small`<br/>The size of the database instance.

The module has two more, which `example/` fills in:

- **`secret_arn`**, required<br/>The secret described [below](#the-secret).
- **`database_password`**, required<br/>The secret's `database_password`. Ephemeral: Terraform writes it to neither state nor plan.

There is no setting for the [registry's other settings](./settings.md), such as telemetry.

## Outputs

`example/` gives them together: `terraform -chdir=example output -json registry`.

| Output | What it is |
|---|---|
| `url` | The registry's address |
| `load_balancer_dns_name` | What `host_name` has to point at |
| `load_balancer_zone_id` | The load balancer's hosted zone, for a Route 53 alias record |
| `bucket` | The bucket with session content |
| `database_identifier` | The RDS instance |
| `log_group` | The log in CloudWatch |
| `cluster` | The ECS cluster |
| `service` | The ECS service |
| `task_definition_arn` | The task definition the service should run |
| `task_subnet_ids` | Where a one-off task runs |
| `task_security_group_id` | The security group of a one-off task |

## What it creates

`<name>` is the setting `name`.

| What | Details |
|---|---|
| Load balancer: `<name>` | Application Load Balancer. HTTPS on 443 with TLS 1.2 or 1.3; nothing on port 80. Asks the registry for `/alive` every 15 seconds |
| ECS cluster, service and task definition: `<name>` | Fargate, x86-64, 0.5 vCPU and 1 GB of memory for each task. No public address |
| Database: `<name>` | RDS Postgres 18, one instance in one availability zone. 20 GB, growing to at most 200. Backups for 7 days. Protected from deletion |
| Database subnet group: `<name>` | The private subnets |
| Bucket: `<name>-<account>-<region>` | Closed to the public, TLS only. Replaced and deleted objects are kept for 8 days |
| Log group: `/ecs/<name>` | Kept for 30 days |
| Two IAM roles: `<name>-execution`, `<name>-task` | [Their permissions](../explanation/aws-security.md#what-the-registry-may-do-in-aws) |
| Three security groups: `<name>-lb`, `<name>-registry`, `<name>-database` | [What they let through](../explanation/aws-security.md#who-can-reach-it) |
| Secret, made by `setup.sh`: `<name>/registry` | Below |

It creates no VPC, subnet, NAT gateway, VPC endpoint, certificate, DNS record or KMS key.

A new version starts beside the old one, which stops once the new one is healthy. If the new one keeps failing, ECS goes back to the old one. A new task has 5 minutes before a failed
health check counts.

## The secret

A JSON object with five values: `database_password`, `signing_pfx`, `signing_password`, `encryption_pfx` and `encryption_password`. The two `_pfx` values are the
[token certificates](./settings.md#token-certificates) in base64. `setup.sh` marks the secret with the tag `protostar-first-invite` once it has made the first invite.

## setup.sh

```text
./setup.sh [setup|check|invite|teardown] [--dir FOLDER]
```

| Command | What it does |
|---|---|
| `setup`, or none | Checks, makes the secret if there is none, applies Terraform's plan after a `yes`, waits until the registry is healthy, and prints the DNS record if the address does not answer yet. The first time, prints an administrator's invite link |
| `check` | Only checks the settings and the account. Creates nothing in AWS |
| `invite` | Prints a new administrator's invite link |
| `teardown` | After you type the host name, removes everything but a last database snapshot, the bucket and the secret |

`--dir` names the folder with `main.tf` and `terraform.tfvars`. Without it, that is `example/`. Every command can be run again after it stopped.

`setup` waits at most 20 minutes for a healthy registry. `PROTOSTAR_WAIT_SECONDS` changes that. It refuses a plan that would delete the database or the bucket.

It exits with 0 when it did what it was asked, 1 when it stopped, and 2 for a command it does not know.
