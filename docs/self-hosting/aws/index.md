---
title: How to run a registry in your company's AWS account
---

# How to run a registry in your company's AWS account

One command, `setup.sh`, makes a registry in a VPC you already have: it runs on ECS Fargate behind an HTTPS load balancer, with a Postgres
database on RDS and an S3 bucket. People join with an invite and sign in with a passkey, so there is no GitHub app to make.

:::warning Not yet run in a real AWS account
This has been tested only against a stand-in for AWS on one computer.
[What that cannot show](https://github.com/voidprojectssoftware/protostar-registry/blob/main/deploy/aws/README.md#how-this-is-tested) includes permissions, network
routes and the load balancer. The times on this page are estimates. Try it in an account where a failed attempt does no harm.
:::

## What to have ready

In AWS:

- **An account in a commercial region.** GovCloud and China do not work.
- **Permission to create** IAM roles, security groups, a load balancer, ECS, RDS, S3, Secrets Manager and CloudWatch Logs resources.
  [What it creates](../../reference/aws-module.md#what-it-creates) is the full list, for whoever has to approve it.
- **A VPC with subnets in two availability zones:**
  - Two for the load balancer. They are public if the registry is to be on the internet, and can be private if it is not.
  - Two private ones for the registry and its database, with a route out through a NAT gateway or similar.
    They can be the same as the load balancer's, if those are private.
- **A host name you will keep,** such as `registry.example.com`, and the right to create a DNS record for it. Passkeys belong to the name. If it changes, no passkey works.
- **An issued certificate** for that name [in AWS Certificate Manager](https://docs.aws.amazon.com/acm/latest/userguide/gs-acm-request-public.html), in the same region.

On your computer: `git`, `terraform` 1.11 or newer, the AWS CLI version 2, `jq`, `openssl` and `curl`.

**If your security team has to agree first,** give them [What a security reviewer asks about the AWS setup](../../explanation/aws-security.md).

## 1. Get the files

Use release v0.24.0 or newer. Take its number from [the releases](https://github.com/voidprojectssoftware/protostar-registry/releases):

```bash
git clone --branch vX.Y.Z https://github.com/voidprojectssoftware/protostar-registry.git
cd protostar-registry/deploy/aws
cp example/terraform.tfvars.example example/terraform.tfvars
```

## 2. Fill in the settings

Open `example/terraform.tfvars` and replace every `REPLACE`. The file explains each setting. Three need a decision:

- **`internal`.** With `true`, only networks connected to the VPC reach the registry, such as an office or a VPN. With `false`, the load balancer is on the internet.
  claude.ai connects from the internet, so it needs `false`, and its addresses in `allowed_cidrs`.
- **`allowed_cidrs`.** The addresses that may open the registry. `["0.0.0.0/0"]` is everybody who can reach the load balancer.
- **`kms_key_arn`.** Set it now if your company requires its own encryption key. A database cannot change its key later.

If your account requires a permissions boundary on new roles, set `permissions_boundary_arn`. The rest is in
[the AWS module's settings](../../reference/aws-module.md#settings).

**If your private subnets have no route out,** the VPC needs endpoints for `secretsmanager`, `logs`, `s3`, `ecr.api` and `ecr.dkr`, and the image has to be in your own ECR.
[Push the `linux/amd64` image there](https://docs.aws.amazon.com/AmazonECR/latest/userguide/docker-push-ecr-image.html), and set `image` to it. GitHub sign-in and claude.ai do not work without a route out.

**Decide where Terraform's state is kept.** By default it is the file `example/terraform.tfstate` on your computer. It holds no secret, but without it these tools cannot
change or remove the registry. If more than one person looks after the registry, keep it in S3: remove the `#` from the `backend` block in `example/main.tf` and name a bucket you have.

## 3. Check

Sign in to AWS, then let `setup.sh` look for mistakes. It creates nothing in AWS:

```bash
aws sso login --profile NAME && export AWS_PROFILE=NAME    # or however you sign in
./setup.sh check
```

It ends with `Everything checked is fine. Nothing was created.` Otherwise each line that starts with `PROBLEM` says what is wrong and what to do.

It looks at the tools, the settings, the certificate, the subnets and their routes, and whether something of that name exists. It does not check that you may create
everything, or that a KMS key's policy lets the registry in.

## 4. Set it up

```bash
./setup.sh
```

It asks twice, and creates nothing before the first answer:

1. Whether this is the right account, and the host name to keep. After `yes`, it makes a database password and the two token certificates, in one secret.
2. Whether to make the changes in Terraform's plan, which it shows. After `yes`, it creates everything and waits until the registry is healthy.

Allow about 20 minutes, most of it for the database. The load balancer, the running registry and the database cost money from the moment they exist.

**If it stops,** it says why. Fix that and run `./setup.sh` again. It continues where it was.

## 5. Create the DNS record

Near the end it prints a record like this. Create it where you manage the name:

```text
registry.example.com   CNAME   protostar-registry-1234567890.us-east-1.elb.amazonaws.com
```

In Route 53, an alias A record to the load balancer does the same.

## 6. Become the first administrator

The last thing it prints is a link. When the DNS record works, open the link, choose a name and make a passkey. Save the recovery codes it shows.

The link makes one account, within 24 hours, for whoever opens it first. If it ran out, `./setup.sh invite` makes another.

## 7. Check that it works

From a computer in one of the `allowed_cidrs`, with your own host name:

```bash
curl -s https://registry.example.com/health; echo
curl -s https://registry.example.com/v1/meta; echo
```

You should see `Healthy`, which says that the registry reaches its database, and an answer that starts with `{"service":"protostar-registry"` and has the version you chose.

Then connect a machine that has [the `protostar` command](/cli). The second command backs up that machine's sessions, so read
[What is stored, and who can read it](../../explanation/what-is-stored.md) first:

```bash
protostar auth login --registry https://registry.example.com
protostar sessions push
protostar sessions list
```

The list shows the sessions you sent. They are in the bucket and the database now.

## Next

1. [Copy the secret](./back-up.md#copy-the-secret) to a safe place. It is the one thing AWS does not back up here.
2. [Invite people](../people/invite-people.md#invite-somebody) at `https://registry.example.com/invites`.
3. When there is a new release, [upgrade](./upgrade.md).
