# A registry in your own AWS account

One command sets up a registry in a VPC you already have: ECS Fargate behind a load balancer with HTTPS, RDS PostgreSQL, an S3
bucket, Secrets Manager and CloudWatch logs. People sign in with passkeys, so there is no GitHub app to make. It takes about 20
minutes, most of it waiting for the database.

## What you need

- Permission to create IAM roles and the resources above, and the AWS CLI (v2) signed in to that account.
- `terraform` 1.11 or newer, `jq`, `openssl` and `curl`.
- A **host name** you will keep. Passkeys belong to it: after a rename, none of them works.
- An issued **certificate** for that name in AWS Certificate Manager, in the same region.
- **Subnets**: two for the load balancer, and two private ones whose route goes out through a NAT gateway or similar.

This works in AWS's commercial regions, not in GovCloud or China.

## Set it up

Use a release, not `main`: `git checkout vX.Y.Z`, v0.24.0 or newer. Then:

```bash
cd deploy/aws
cp example/terraform.tfvars.example example/terraform.tfvars   # then fill it in
./setup.sh check    # finds mistakes, creates nothing
./setup.sh
```

It shows the account and the plan and asks before it creates anything. At the end it prints the DNS record to create and the link
that makes the first administrator's account, which works once, within 24 hours. If anything fails on the way, fix what it names and
run `./setup.sh` again: it continues where it stopped.

**Keep Terraform's state.** By default it is the file `example/terraform.tfstate`. It holds no secret, but without it nobody can
change or remove the registry with these tools. `example/main.tf` shows how to keep it in S3, and how to keep the whole folder in a
repository of your own.

## What to back up

The database has automatic backups for 7 days, and the bucket keeps replaced and deleted objects for 8. The secret
`protostar-registry/registry` has no backup. It holds the database password and the two certificates that tokens are signed and
encrypted with. **Without it everybody is signed out**, so put a copy in your password manager:

```bash
(umask 077; aws secretsmanager get-secret-value --secret-id protostar-registry/registry --query SecretString --output text > registry-secret.json)
```

To put it back: `aws secretsmanager create-secret --name protostar-registry/registry --secret-string file://registry-secret.json`.
Do not turn on rotation for the secret or change its values: the database would not learn of a new password.

## Upgrade

Check out the newer release and run `./setup.sh`. The new version migrates the database, and the old one serves until the new one is
healthy. Migrations only go forward, so note the time first: to go back, restore the database to a moment before it
([RDS guide](https://docs.aws.amazon.com/AmazonRDS/latest/UserGuide/USER_PIT.html)).

If you set `image` yourself, change it too. For a copy in ECR, copy the `linux/amd64` image.

## Day to day

| To | Do |
|---|---|
| Invite people | An administrator opens `https://<host name>/invites` |
| Make another administrator | `./setup.sh invite` |
| Read the log | `aws logs tail /ecs/protostar-registry --follow` |
| Change a setting | Edit `terraform.tfvars`, run `./setup.sh` |
| Offer GitHub sign-in too | Below |

The invite link passes through the log, because that is how a one-off ECS task answers. `setup.sh` deletes that log stream once it has
read it. If your account copies logs elsewhere as they arrive, the link is there too, until it is used or a day old.

**GitHub sign-in.** Make a GitHub OAuth app with the callback `https://<host name>/signin-github`. Write
`{"client_id": "...", "client_secret": "..."}` to a file, run
`aws secretsmanager create-secret --name protostar-registry/github --secret-string file://github.json`, delete the file, set
`github_secret_arn` to the ARN it prints, and run `./setup.sh`. New people still need an invite.

## Remove it

```bash
./setup.sh teardown
```

It asks for the host name, then removes everything except the data: a last database snapshot, the bucket and the secret stay, and it
prints how to delete those. `terraform destroy` on its own stops at the database and the bucket. Making a registry again from what
is left is not automated.

## How this is tested

`terraform -chdir=deploy/aws/module test` checks the plan with AWS mocked. `deploy/aws/test/e2e.sh IMAGE` runs `setup.sh` from start to
teardown against [moto](https://docs.getmoto.org) with real containers behind it. That cannot show whether the IAM policies,
security groups, KMS key policies and VPC routes let everything through, how the load balancer behaves, how AWS stops a failing
deployment, or how long anything takes.
