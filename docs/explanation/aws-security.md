---
sidebar_position: 6
title: What a security reviewer asks about the AWS setup
sidebar_label: Security of the AWS setup
---

# What a security reviewer asks about the AWS setup

This is about the registry that [`setup.sh`](../self-hosting/aws/index.md) makes in your AWS account. It describes what the code asks AWS for. The setup has not yet been run in a real
account, so nobody has seen AWS enforce it.

What the registry itself stores, and what its users can see of each other, is the same everywhere:
[What is stored, and who can read it](./what-is-stored.md). The short of it is that sessions are kept as they were, secrets included, and that whoever can read the storage can read everything.
In AWS, that makes your account's permissions the real protection.

## Who can reach it

```text
allowed_cidrs --HTTPS 443--> load balancer
load balancer --HTTP 8080--> registry
registry      --TLS 5432---> database
registry      --HTTPS 443--> anywhere
```

- **From outside:** only the load balancer, only on 443, and only from the ranges in `allowed_cidrs`. By default it has private addresses. With `internal = false` it is on the internet.
- **The registry** has no public address and accepts connections only from the load balancer.
- **The database** is not public and accepts connections only from the registry.
- **Outwards,** the registry may open HTTPS connections to any address. It needs that for its image, for AWS itself, for GitHub if you offer it, and to look up clients such as claude.ai. To narrow
  it, use your network's own firewall.

Each arrow is a security group rule that names the group on the other side, not an address range, apart from the first and the last.

## What is encrypted

| Where | How |
|---|---|
| From people to the load balancer | TLS 1.2 or 1.3, with your certificate |
| From the load balancer to the registry | **Not encrypted.** Plain HTTP inside the VPC |
| From the registry to the database | TLS. The registry refuses a database whose certificate Amazon did not issue for that name |
| From the registry to the bucket and other AWS services | HTTPS. The bucket refuses anything else |
| The database, its backups and snapshots | With `kms_key_arn`, or RDS's own key |
| The bucket | With `kms_key_arn`, or S3's own encryption |
| The secret | With `kms_key_arn`, or Secrets Manager's own key |
| The log | CloudWatch's own encryption, also when you set `kms_key_arn` |

This is encryption by AWS. It protects against a lost disk, not against somebody whom your account lets read the data.

## Where the secrets are

`setup.sh` makes the database password and the two token certificates on the computer it runs on, and puts them in one secret in Secrets Manager. It passes them through files that only that user can
read, deletes the files, and shows the values to nobody.

From there, ECS gives them to the registry as environment variables when it starts. They are not in the task definition, which has only the secret's address. Terraform hands the password to RDS
without writing it to its state or its plan. The test against the stand-in searches state, plan, output, arguments, log and task definition for the five values and finds none.

The database password is never rotated, and the certificates last ten years. Turning on rotation in Secrets Manager breaks the registry.

The registry stores sign-in secrets, such as recovery codes and access tokens, only as hashes, in the database.

## What the registry may do in AWS

Two roles, both only for ECS tasks:

| Role | Used by | May do |
|---|---|---|
| `<name>-task` | The registry | Read, write and delete objects in its bucket, and list it |
| `<name>-execution` | ECS, to start the registry | Read the secret, and the GitHub one if there is one. Write to the registry's log. Pull the image, if it is in your ECR |

With `kms_key_arn`, both may also decrypt with that key, and the first may make data keys with it. The one permission on `*` is `ecr:GetAuthorizationToken`, for an image in ECR, because AWS offers it no
other way. Neither role may change IAM, and both take a permissions boundary.

Whoever runs `setup.sh` needs far more, since it creates roles, a database and a load balancer. The registry never has that person's permissions.

## Who in your account can read what

| Whoever may | Can read |
|---|---|
| Read objects in the bucket | Every session, as it was. The bucket's policy does not keep out anybody whom IAM lets in |
| Restore or share a database snapshot | Everything in the database: skills, memory, session titles, the search index |
| Read the secret | The database password, and the keys that sign and encrypt sign-in tokens |
| Run ECS tasks with the registry's roles | All of the above |
| Read the log | Ids, counts, errors, and the text of database queries without their values. While `setup.sh invite` runs, also an administrator's invite link |

Administrators of the AWS account can do all of these. An administrator of the registry can do none of them.

To narrow it, review who has these permissions, and consider your own KMS key, whose policy then decides too.

## What it logs

The registry writes to CloudWatch, where the log is kept for 30 days. It logs sign-ins with a password or a recovery code by account id, refused sign-ins, and what its background work did. It does not log what people store.

It does not log who read what.

An invite link passes through this log, because that is how a one-off task answers. `setup.sh` deletes that part of the log once it has the link. If your account copies logs elsewhere as they
arrive, the link is there too. It works once, for 24 hours.

## How long data stays

Sessions stay until their owner deletes them. After that, the bucket keeps the deleted objects for 8 days, and the database's backups go back 7 days. Snapshots stay until somebody deletes them, and
`teardown` leaves one. To remove a leaked password for certain, change the password.

## What it does not do

- No web application firewall, and no limit on how often somebody may try. The registry's own sign-in has [nothing that can be guessed](./sign-in.md#three-ways-in).
- No access log of the load balancer or the bucket. Turn on S3 data events in CloudTrail if you need a record of who read the bucket.
- No alarms.
- No second database in another availability zone. If its zone fails, the registry is down until the zone is back.
- No company sign-in, such as SAML or your own OpenID Connect provider. People have accounts of their own.
- No way to close an account. When somebody leaves, you can end every sign-in they have by [making a recovery link with
  `--sign-out-everywhere`](../self-hosting/aws/upgrade.md#get-somebody-back-in) and giving it to nobody. Their passkey still signs in after that. Only the network then keeps them out: `internal`, `allowed_cidrs`, and who is on your VPN.
- No tested way to restore the data. [What it would take](../self-hosting/aws/upgrade.md#go-back-to-the-version-you-had) is written down.
- The image is named by its version, not by its digest, and comes from GitHub's registry unless you copy it to your own.

[The AWS module and `setup.sh`](../reference/aws-module.md) lists everything it creates.
