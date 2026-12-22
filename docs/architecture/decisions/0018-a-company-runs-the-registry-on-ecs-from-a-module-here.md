# 0018. A company runs the registry on ECS Fargate, from a Terraform module in this repository

- **Status:** Proposed
- **Date:** 2026-12-21
- **Related:** ADR 0013 and 0016 (the bucket), ADR 0015 (the hosted registry on Lambda), ADR 0017 (passkeys and invites)

## Context

Somebody with an AWS account, a VPC and a host name should get a registry for their company from public code alone, with as few
decisions and steps as possible. ADR 0015's shape (Lambda, CloudFront, a database that sleeps) suits a registry that is idle most of
the time, and pays for that with moving parts: scheduled commands, an origin secret, lower upload limits, cold starts.

## Decision

**ECS Fargate behind an Application Load Balancer, with RDS and S3** (`deploy/aws/module`). The registry is one long-lived process, and
this runs it as one, with its defaults. The module uses an existing VPC and creates none.

**A setup command around Terraform** (`deploy/aws/setup.sh`), because three things do not belong in Terraform: checking the account
before anything exists, making secrets, and running `create-invite` once the registry is healthy.

**Secrets are made by the command, in one Secrets Manager secret, before Terraform runs.** One call, so a failure never leaves half of
it, and a rerun finds the same password that the database got. Terraform hands the password to RDS through an ephemeral value and a
write-only argument, so it is in neither state nor plan. The registry gets it as `PGPASSWORD`, which Npgsql reads when the connection
string has no password. So the connection string is not a secret, and no second secret has to be derived from the first.

**The image carries Amazon's RDS authorities,** as a file kept in this repository, and the module asks for `SSL Mode=VerifyFull`. Amazon
replaces the file at its address in place, so a download pinned by checksum would one day fail every build of the image. A new
region's or a renewed authority needs the file updated here.

**`SignIn__Key` is not set.** It exists for a database that sleeps ([why](../../explanation/sign-in.md#the-key-that-lets-the-database-sleep)), and this
one does not.

**Data outlives a teardown.** RDS deletion protection and a bucket that is never empty stop a plain `terraform destroy`. The teardown
command lifts the first and still leaves a snapshot, the bucket and the secret.

## Consequences

- Terraform 1.11 is the oldest that works.
- RDS must not rotate the password by itself: running tasks would keep the old one.
- The repository now has Terraform, a shell command with tests against a stand-in for AWS, and a CI job for them. No test
  reaches a real account.
