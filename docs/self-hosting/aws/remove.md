---
sidebar_position: 3
title: How to remove a registry from AWS
sidebar_label: Remove it
---

# How to remove a registry from AWS

This has been tested only against a stand-in for AWS, not yet in a real account.

## Stop it and keep the data

In `deploy/aws`, signed in to the same AWS account:

```bash
./setup.sh teardown
```

Type the registry's host name when it asks. There is no other question after that.

It removes the load balancer, the running registry, the database instance, the roles, the security groups and the log. It keeps:

- a last snapshot of the database, `protostar-registry-final`, and its automatic backups for up to 7 days
- the bucket with every session's content
- the secret with the password and the certificates

AWS charges for these. Then remove the DNS record, and the certificate if nothing else uses it.

**If it stops,** nothing that holds data was deleted. Fix what it names and run it again.

**Do not use `terraform destroy`.** It stops at the database and the bucket, which are protected, after it has removed other parts. `./setup.sh` puts those back.

## Delete the data too

This cannot be undone. The commands are the ones that `teardown` prints, with your names:

```bash
aws rds delete-db-snapshot --region us-east-1 --db-snapshot-identifier protostar-registry-final
aws secretsmanager delete-secret --region us-east-1 --secret-id protostar-registry/registry
```

AWS keeps the deleted secret for 30 days, in case you want it back.

For the bucket, choose **Empty** and then **Delete** in the S3 console. It keeps earlier versions, which `aws s3 rb --force` does not remove.

If you made `protostar-registry/github` for GitHub sign-in, delete that secret as well.

## Start again

**With the old data:** there is no command that makes a registry from what is left.

**With nothing, under the same name:** delete the bucket first, because `setup.sh` refuses one from an earlier registry. If you kept the secret, `setup.sh` uses it again and does not make a first
invite by itself. Run `./setup.sh invite` after it.
