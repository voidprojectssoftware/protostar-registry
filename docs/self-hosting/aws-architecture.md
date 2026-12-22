---
sidebar_position: 3.5
title: An architecture for the registry on AWS
sidebar_label: "On AWS: the architecture"
---

# An architecture for the registry on AWS

This is for a team that will run a registry for its company in its own AWS account, with its own modules, pipeline and review. It says what the registry needs, what we would build on AWS and why,
and what you have to decide. Nothing here depends on a program or a module of ours.

It comes from the registry's code and from tests of its container. **This architecture has not yet run in a real AWS account.**

## The parts

```text
people and their machines
          |
          |  HTTPS 443
          v
+-------------------+      +------------------+
| load balancer     |      | secrets          |
| TLS certificate   |      +------------------+
+-------------------+               |
          |  HTTP 8080              |  at start
          v                         v
+---------------------------------------------+
| the registry: one container, always on      |
+---------------------------------------------+
     |               |                 |
     | TLS 5432      | HTTPS           | HTTPS
     v               v                 v
 PostgreSQL       S3 bucket        GitHub and
 people, skills,  what is in       client documents,
 memory, index    the sessions     if you use them
```

The registry keeps nothing itself. The database and the bucket are the two things to protect, and they belong together: [each is of no use without the other](../explanation/keeping-data-safe.md#why-a-backup-has-two-halves).

### The registry

- **For:** the API, the sign-in pages and the MCP endpoint, and work in the background.
- **Requires:** somewhere that runs one container all the time, with half a processor and 1 GB of memory to begin with. That size is our estimate, not a measurement of a busy one.
- **We chose:** an ECS service on Fargate. There is no machine to patch, and the role that reads the bucket belongs to the container alone.
- **Would also do:** EKS or another Kubernetes, ECS on EC2, or Docker on an instance.

### The load balancer

- **For:** ending TLS, and being the only way in.
- **Requires:** a certificate for the registry's host name, requests of up to 100 MB let through, and a health check on `/alive`.
- **We chose:** an Application Load Balancer that listens on 443 only, with a certificate from ACM.
- **Would also do:** an ingress you already have, or any reverse proxy.

If a web application firewall stands in front, expect to make exceptions. Sessions are full of shell commands and SQL, and are sent in bodies of up to 16 MB, which common rule sets refuse.

### The database

- **For:** accounts, projects, skills, agents, memory, the search index, and what is known about each session.
- **Requires:** PostgreSQL 18, reachable over TLS, with an empty database and a user who owns it. No extensions.
- **We chose:** RDS for PostgreSQL 18, encrypted, not public, with daily backups and deletion protection. `db.t4g.small` with 20 GB that can grow is our starting point.
- **Would also do:** Aurora PostgreSQL 18, or a PostgreSQL 18 your company already runs.

**Checking the certificate of RDS takes a file.** With `SSL Mode=VerifyFull` in the connection string, the registry refuses a certificate whose authority it does not know. Amazon signs those of RDS with
[authorities of its own](https://docs.aws.amazon.com/AmazonRDS/latest/UserGuide/UsingWithRDS.SSL.html), which the image of v0.23.0 does not have. Add Amazon's bundle in an image built on ours, and name it with `Root Certificate=<path>`.
`SSL Mode=Require` needs no file. It encrypts, but does not check who answers.

### The bucket

- **For:** the content of sessions, which is most of the data.
- **Requires:** a bucket that no other registry uses. The registry reads, writes, deletes and lists objects, and nothing else.
- **We chose:** S3 with public access blocked, encryption on, plain HTTP refused, and old versions of objects kept for 8 days, a day longer than the database's backups.
- **Would also do:** any S3-compatible store. A folder works on a single machine; on a shared file system nobody has tested it.

### The secrets

- **For:** the database password, and two certificates that sign and encrypt sign-in tokens.
- **Requires:** that the registry gets them as environment variables when it starts, and that they stay the same. New certificates sign everybody out.
- **We chose:** Secrets Manager, read by ECS and not by the registry.
- **Would also do:** Parameter Store, or whatever your platform already uses for secrets.

Do not turn on rotation of the database password, which is on when RDS manages the password itself. The registry reads the password at start and would go on with the old one until it is restarted.

### Logs

The registry writes JSON lines to standard output. We chose CloudWatch Logs. Any log driver will do.

## What the container expects

The parts above follow from the container's contract. In short:

- One image, plain HTTP on port 8080.
- `/alive` for the load balancer. `/health` also asks the database, so use it to watch and not to restart.
- It changes its own database when it starts, before it answers. Leave five minutes before the platform gives up on it.
- One copy is enough. In a rolling deploy, start the new one before stopping the old.
- It finishes its requests on `SIGTERM`, for up to 30 seconds. ECS waits 30 by default, so set `stopTimeout` to 60.

[What the container needs, and how it behaves](../reference/container.md) has all of it, with the settings, the secrets and the connections it opens.

## What you have to decide

| Decision | We suggest | Because |
|---|---|---|
| **Who can reach it** | Private addresses, for your VPN and office networks | A registry holds originals of sessions, secrets included. A network limit also covers what sign-in does not: there is no way yet to close an account |
| **The host name** | A name of your own that will never change | Passkeys belong to it. After a change, nobody's passkey works |
| **How people sign in** | Passkeys, by invite. GitHub besides, if everybody has it | A passkey cannot be guessed or phished, and needs no other service. [They compare like this](./people/choose-sign-in.md). SAML and your own identity provider are not supported |
| **Whose encryption key** | AWS's own, unless your rules ask for yours | Both encrypt. Your own KMS key adds a second policy that decides who can read, and one more thing whose loss loses the data |
| **One zone or two** | One | When the zone fails, the registry is away until it is back. Machines still have their own sessions, and send them then. A second database costs about as much again |
| **How long to keep things** | 7 days of database backups, and old objects for a day longer | Enough to notice a mistake. A deleted session lives on for that long. The registry itself deletes nothing by age |
| **Where logs go** | Where your other logs go, for 30 days | They hold ids and errors, and no content |
| **The way out** | HTTPS to anywhere, through your NAT | For the image, GitHub and claude.ai. With only AWS endpoints and the image in your ECR, passkeys and the CLI still work |

A client such as claude.ai runs on its vendor's servers, so it reaches only a registry that is open to the internet.

[What a security reviewer asks](../explanation/aws-security.md) goes through the same design from the other side.

## Why a container that is always on, and not Lambda

The registry can run on Lambda, and [its settings for that](./aws-lambda.md) are documented. It suits one person who wants to pay almost nothing while it sleeps. For a company we suggest the container:

- **It works between requests.** It joins small pieces of sessions, improves its index and cleans its store. A function is frozen then, and each of these becomes a scheduled task that you build and watch.
- **Lambda takes at most 6 MB a request.** The registry has to be told smaller limits, and larger skills cannot be sent.
- **There is less to build.** No adapter, no function address to guard with a secret header, no first request that waits for a sleeping database.

[Why the Lambda settings are what they are](../explanation/lambda-settings.md) has the details.

## Building it

We suggest Terraform: the parts are ordinary AWS resources, a plan shows a change before it is made, and it fits into the repository, the pipeline and the review you already have. There is no released module of ours, and you do not need one.

Two things deserve care, whatever you build with:

- **Keep the secrets out of Terraform's state,** which more people can read than you may think. Ephemeral values and write-only arguments do that.
- **Protect the database and the bucket from being destroyed,** with deletion protection and `prevent_destroy`. Recreating either loses everybody's data.

When it runs, make the first administrator with [`create-invite --admin`](../reference/commands.md#create-invite), as a one-off task from the same task definition. Its answer, a link that works once and for 24 hours, is in that task's log. Then
[invite the others](./people/invite-people.md).

Before each upgrade, take a snapshot of the database: [a registry cannot go back to an older release without one](../explanation/keeping-data-safe.md#it-migrates-itself-when-it-starts). Nobody has yet restored a registry from an RDS snapshot
and a bucket with versions, so try it once on a copy before you rely on it.
