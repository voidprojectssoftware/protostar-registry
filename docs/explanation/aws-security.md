---
sidebar_position: 6
title: What a security reviewer asks about a registry on AWS
sidebar_label: Security on AWS
---

# What a security reviewer asks about a registry on AWS

This is about [the architecture we suggest for AWS](../self-hosting/aws-architecture.md). It separates what the registry does by itself, what the infrastructure has to do, and what stays with you. If you build it another way, the second
list is what to check your own design against. The architecture has not yet run in a real AWS account.

What the registry stores, and what its users can see of each other, is the same everywhere:
[What is stored, and who can read it](./what-is-stored.md). The short of it: sessions are kept as they were, secrets included, and whoever can read the storage can read everything.
On AWS, that makes your account's permissions the real protection.

## Who does what

**The registry, wherever it runs:**

- Signs people in, and shows each of them only what is theirs.
- Keeps invites, recovery codes and access tokens only as hashes.
- Refuses to start without its token certificates, or with a bucket that belongs to another database.
- Hides the secrets it recognises when it shows a session, unless its owner asks for the original.

**The infrastructure, whoever writes it:**

- Lets the load balancer reach the registry, the registry reach the database, and nothing else reach either.
- Encrypts the database, the bucket and the secrets at rest, and every connection but the one from the load balancer to the registry.
- Gives the registry a role for its own bucket and nothing more.
- Keeps secrets out of the task definition, the log, and Terraform's state and plan.
- Keeps backups, and protects the database and the bucket from being deleted.

**You, whatever builds it:**

- Which networks may reach it, and who is on them.
- Who in the AWS account can read the bucket, the database's snapshots and the secrets.
- Alarms, access logs and a firewall, if you want them.
- Upgrades, a tried restore, and what happens when somebody leaves.

## Who can reach it

```text
your networks --HTTPS 443--> load balancer
load balancer --HTTP 8080--> registry
registry      --TLS 5432---> database
registry      --HTTPS 443--> anywhere
```

- **From outside:** only the load balancer, only on 443, and only from the ranges you name. We suggest private addresses for it.
- **The registry** has no public address and accepts connections only from the load balancer.
- **The database** is not public and accepts connections only from the registry.
- **Outwards,** the registry opens HTTPS connections to AWS, to GitHub if people sign in with it, and to clients such as claude.ai, whose description it reads. Security groups cannot name hosts, so narrowing this takes your network's own firewall.

Between the parts, let each security group name the group on the other side and not a range of addresses.

## What is encrypted

| Where | How |
|---|---|
| From people to the load balancer | TLS 1.2 or 1.3, with your certificate |
| From the load balancer to the registry | **Not encrypted.** Plain HTTP inside the VPC |
| From the registry to the database | TLS. With `SSL Mode=VerifyFull` the registry also refuses a database whose certificate it cannot verify. [That takes Amazon's certificate bundle](../self-hosting/aws-architecture.md#the-database) |
| From the registry to the bucket | HTTPS. Let the bucket's policy refuse anything else |
| The database, its backups and snapshots | RDS encryption, with AWS's key or yours. It has to be chosen when the database is made |
| The bucket and the secrets | AWS's key or yours |
| The log | CloudWatch's own encryption, or your key if you set one on the log group |

If the stretch to the registry has to be encrypted too, the registry can [serve HTTPS itself](../reference/settings.md#host).

Encryption at rest protects against a lost disk, not against somebody whom your account lets read the data.

## Where the secrets are

There are five: the database password, and two certificates with a password each. ECS gives them to the registry as environment variables when it starts, so the task definition holds only the address of each. Inside the container, whoever can run a command in it can read them.

Terraform records what it creates. Unless a secret goes in as an ephemeral value or a write-only argument, it is in the state in plain text.

Neither the database password nor the certificates are ever replaced by the registry. A new password needs a restart. New certificates sign everybody out, and [the old ones last ten years](../self-hosting/operations/token-keys.md) if they were made with our script.

## What the registry may do in AWS

Two roles, both only for ECS tasks:

| Role | Used by | Needs |
|---|---|---|
| Task role | The registry | `s3:GetObject`, `s3:PutObject` and `s3:DeleteObject` on the objects of its bucket, `s3:ListBucket` on the bucket |
| Execution role | ECS, to start the registry | To read the secrets, write to the registry's log group, and pull the image if it is in your ECR |

With your own KMS key, the task role also needs `kms:Decrypt` and `kms:GenerateDataKey`, and the execution role `kms:Decrypt`. Pulling from ECR needs `ecr:GetAuthorizationToken` on `*`, because AWS offers it no
other way. Neither role needs anything in IAM, and a permissions boundary fits on both.

Whoever applies the infrastructure needs far more. The registry never has that person's permissions.

## Who in your account can read what

| Whoever may | Can read |
|---|---|
| Read objects in the bucket | Every session, as it was |
| Restore or share a database snapshot | Everything in the database: skills, memory, session titles, the search index |
| Read the secrets | The database password, and the keys that sign and encrypt sign-in tokens |
| Run tasks with the registry's roles, or commands in its container | All of the above |
| Read the log | Ids, counts, errors, and the text of database queries without their values. After a one-off task that made an invite, also that link |

Administrators of the AWS account can do all of these. An administrator of the registry can do none of them.

To narrow it, review who has these permissions, and consider your own KMS key, whose policy then decides too.

## What it logs

The registry logs sign-ins with a password or a recovery code by account id, refused sign-ins, and what its background work did. It does not log what people store, and it does not log who read what.

**The first administrator's invite link passes through the log** when it is made with a one-off task, because that is how such a task answers. It works once, for 24 hours. Use it at once, or delete that log stream. If your account copies logs elsewhere, the link is there too.

## How long data stays

Sessions stay until their owner deletes them. After that, they are in the bucket for as long as it keeps old versions, and what the database knew of them is in its backups. With our suggestion that is 8 and 7 days. A snapshot made by hand, or when the database is removed, stays until somebody deletes it.

To remove a leaked password for certain, change the password.

## What nobody does unless you add it

- **A web application firewall, or a limit on how often somebody may try.** The registry's own sign-in has [nothing that can be guessed](./sign-in.md#three-ways-in), and it has no such limit.
- **A record of who read the bucket or came through the load balancer.** S3 data events in CloudTrail and the load balancer's access log give that.
- **Alarms.**
- **A second zone for the database.** We suggest one, so when it fails, the registry is down until it is back.
- **An image fixed by its digest.** A release's tag does not move, but only a digest proves it. The image comes from GitHub's registry unless you copy it to your own.

## What the registry cannot do yet

- **Company sign-in,** such as SAML or your own OpenID Connect provider. People have accounts of their own.
- **Closing an account.** When somebody leaves, you can end every sign-in they have with [`create-recovery-link <account> --sign-out-everywhere`](../self-hosting/people/recover-an-account.md#if-a-device-was-stolen), and give the link to nobody. Their passkey still signs in after that. Only the network then keeps them out.
