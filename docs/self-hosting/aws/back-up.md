---
sidebar_position: 2
title: How to back up a registry in AWS
sidebar_label: Back it up
---

# How to back up a registry in AWS

AWS keeps earlier states of the data by itself. You have to copy two things: the secret, and Terraform's state.

| What | How it is backed up |
|---|---|
| The database | AWS makes automatic backups and keeps them for 7 days |
| Session content | The bucket keeps replaced and deleted objects for 8 days |
| The secret `protostar-registry/registry` | Not at all. [Copy it](#copy-the-secret) |
| Terraform's state | Not at all. Copy `terraform.tfstate`, or [keep it in a bucket](./index.md#2-fill-in-the-settings) that keeps versions |

With another `name`, the secret is `<name>/registry`.

## Copy the secret

It holds the database password and the two certificates that tokens are signed and encrypted with. Without it the registry cannot start again, and new certificates would sign everybody out.

1. Write it to a file that only you can read:
   ```bash
   (umask 077; aws secretsmanager get-secret-value --region us-east-1 --secret-id protostar-registry/registry --query SecretString --output text > registry-secret.json)
   ```
2. Put the content in your company's password manager.
3. Delete the file:
   ```bash
   rm registry-secret.json
   ```

Once is enough. The secret does not change, also not in an upgrade.

**Do not turn on rotation for it, and do not edit it.** The database would not learn of a new password, and new certificates sign everybody out.

## Put the secret back

If the secret was deleted less than 30 days ago, AWS may still have it:

```bash
aws secretsmanager restore-secret --region us-east-1 --secret-id protostar-registry/registry
```

Otherwise, create it from your copy. If you set `kms_key_arn`, add `--kms-key-id` with it:

```bash
aws secretsmanager create-secret --region us-east-1 --name protostar-registry/registry --secret-string file://registry-secret.json
```

Then run `./setup.sh`, which gives the registry the new secret's ARN. It also makes an administrator's invite again, which you can ignore: it runs out in 24 hours.

## Restore the data

There is no command for it, and nobody has practised it. [Go back to the version you had](./upgrade.md#go-back-to-the-version-you-had) says what it takes. It is the same after a mistake or a loss.
