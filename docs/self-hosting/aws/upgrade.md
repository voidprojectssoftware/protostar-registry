---
sidebar_position: 1
title: How to upgrade or change a registry in AWS
sidebar_label: Upgrade or change it
---

# How to upgrade or change a registry in AWS

For a registry made with [`setup.sh`](./index.md). It has been tested only against a stand-in for AWS, not yet in a real account.

You need the folder with `terraform.tfvars`, and Terraform's state. Run the commands in `deploy/aws`, signed in to the same AWS account.

## Upgrade to a new version

1. Read the [release notes](https://github.com/voidprojectssoftware/protostar-registry/releases).
2. Write down the time. [Going back](#go-back-to-the-version-you-had) needs it.
3. Get the new release. Your settings and state stay where they are:
   ```bash
   git fetch --tags && git checkout vX.Y.Z
   ```
   - **If you set `image`,** change it too. For a copy in ECR, push the new `linux/amd64` image first.
   - **If your folder is in a repository of your own,** also change `?ref=vX.Y.Z` in its `main.tf`, and give `setup.sh` the folder with `--dir`.
4. Run it, and answer `yes` to the plan:
   ```bash
   ./setup.sh
   ```

The new version changes the database as it starts. The old one keeps serving until the new one is healthy. When the script says `Healthy`, `/v1/meta` on your registry shows the new version.

**If the new version does not start,** the script shows its log and what to do, and the old one goes on serving. If the new version had already changed the database, the old one cannot start again
by itself, so fix the cause soon.

## Go back to the version you had

There is no command for this, and nobody has practised it. Migrations only go forward, so an older version refuses a database that a newer one changed. You have to put the data back too:

- **The database:** [restore it to a moment before the upgrade](https://docs.aws.amazon.com/AmazonRDS/latest/UserGuide/USER_PIT.html), at most 7 days ago. AWS makes a second database beside
  the first. The registry goes on using the first until the restored one takes its place, in Terraform's state too.
- **The bucket:** objects that the registry deleted since then have to be brought back from their
  [earlier versions](https://docs.aws.amazon.com/AmazonS3/latest/userguide/DeletedObjects.html), which are kept for 8 days. The registry reads only current versions.

What was stored after that moment is lost. If this matters to you, practise it on a registry with nothing in it before you need it.

## Change a setting

Edit `terraform.tfvars`, run `./setup.sh`, and read the plan before you answer `yes`. The script does not apply a plan that would delete the database or the bucket, which a new `name`,
`region` or `kms_key_arn` would. For a second registry, use a copy of the folder and another `name`.

A new `host_name` needs a certificate that covers it, and then nobody's passkey works. Each person needs a recovery code or [a link](#get-somebody-back-in) to get in.

## Offer GitHub sign-in too

1. [Make a GitHub OAuth app](https://github.com/settings/applications/new) with the callback `https://registry.example.com/signin-github`.
2. Write its id and secret to a file, `github.json`:
   ```json
   {"client_id": "...", "client_secret": "..."}
   ```
3. Put them in a secret, and delete the file. If you set `kms_key_arn`, add `--kms-key-id` with it:
   ```bash
   aws secretsmanager create-secret --region us-east-1 --name protostar-registry/github --secret-string file://github.json
   rm github.json
   ```
4. Set `github_secret_arn` to the ARN it printed, and run `./setup.sh`.

People still need an invite to join.

## Make another administrator

```bash
./setup.sh invite
```

This prints a new administrator's invite link. It works once, within 24 hours. Administrators invite everybody else at `/invites`.

## Read the log

```bash
aws logs tail /ecs/protostar-registry --region us-east-1 --follow
```

With another `name`, the log is `/ecs/<name>`.

## Get somebody back in

First see [what the person still has](../people/recover-an-account.md). If they need a link, `setup.sh` has no command for it. This starts the task that `./setup.sh invite` starts, with
another command. It has not been tried in a real account:

```bash
ACCOUNT=ada          # the person's name or account id
export AWS_REGION=us-east-1
terraform -chdir=example output -json registry > registry.json
TASK=$(aws ecs run-task --launch-type FARGATE \
  --cluster "$(jq -r .cluster registry.json)" \
  --task-definition "$(jq -r .task_definition_arn registry.json)" \
  --network-configuration "$(jq -c '{awsvpcConfiguration: {subnets: .task_subnet_ids, securityGroups: [.task_security_group_id], assignPublicIp: "DISABLED"}}' registry.json)" \
  --overrides "$(jq -nc --arg account "$ACCOUNT" '{containerOverrides: [{name: "registry", command: ["create-recovery-link", $account]}]}')" \
  --query 'tasks[0].taskArn' --output text)
aws ecs wait tasks-stopped --cluster "$(jq -r .cluster registry.json)" --tasks "$TASK"
aws logs get-log-events --log-group-name "$(jq -r .log_group registry.json)" --log-stream-name "registry/registry/${TASK##*/}" \
  --query 'events[].message' --output text | grep -o 'https://[^[:space:]]*/recover#[^[:space:]]*'
```

Give the link to that person only. It works once, within 24 hours. Then delete it from the log, where others can read it:

```bash
aws logs delete-log-stream --log-group-name "$(jq -r .log_group registry.json)" --log-stream-name "registry/registry/${TASK##*/}"
rm registry.json
```

For a stolen device, add `"--sign-out-everywhere"` after `$account`.
