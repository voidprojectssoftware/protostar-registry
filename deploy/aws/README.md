# A registry in your own AWS account

`setup.sh` makes a registry in a VPC you already have, with the Terraform module in `module/`. It has not yet been run in a real AWS
account.

| I want to... | Read |
|---|---|
| Set one up | [How to run a registry in your company's AWS account](../../docs/self-hosting/aws/index.md) |
| Upgrade or change it, or offer GitHub sign-in | [How to upgrade or change a registry in AWS](../../docs/self-hosting/aws/upgrade.md) |
| Remove it | [How to remove a registry from AWS](../../docs/self-hosting/aws/remove.md) |
| Know what a setting does, or what it creates | [The AWS module and setup.sh](../../docs/reference/aws-module.md) |
| Answer a security review | [What a security reviewer asks about the AWS setup](../../docs/explanation/aws-security.md) |
| Know why it is built this way | [ADR 0018](../../docs/architecture/decisions/0018-a-company-runs-the-registry-on-ecs-from-a-module-here.md) |

In short, from a release and not from `main`:

```bash
cp example/terraform.tfvars.example example/terraform.tfvars   # then fill it in
./setup.sh check
./setup.sh
```

`./setup.sh --help` lists the commands. Keep `example/terraform.tfstate`: git ignores it, and without it these tools cannot change or
remove the registry.

## What to back up

The secret `<name>/registry`, which AWS does not back up, and Terraform's state.
[How to back up a registry in AWS](../../docs/self-hosting/aws/back-up.md) has the commands, and how to put the secret back.

## How this is tested

`terraform -chdir=deploy/aws/module test` checks the plan with AWS mocked. `deploy/aws/test/e2e.sh IMAGE` runs `setup.sh` from start to
teardown against [moto](https://docs.getmoto.org) with real containers behind it. That cannot show whether the IAM policies,
security groups, KMS key policies and VPC routes let everything through, how the load balancer behaves, how AWS stops a failing
deployment, or how long anything takes.
