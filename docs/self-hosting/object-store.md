---
sidebar_position: 5.5
title: Choose where session content is stored
---

# Choose where session content is stored

The registry keeps session transcript content outside Postgres, in one of two places. `ObjectStore__Provider` picks
which ([ADR 0013](../architecture/decisions/0013-blob-storage-is-a-provider.md)):

| `ObjectStore__Provider` | Stores content in | Pick it when |
|---|---|---|
| `s3` (the default) | Any S3-compatible object store: RustFS or MinIO beside the registry, AWS S3, Cloudflare R2, Backblaze B2, Wasabi, Google Cloud Storage through its S3 interoperability | You already run an object store, you want the cloud to keep the content, or several registry hosts serve one registry |
| `filesystem` | A folder the registry container can write to, usually a Docker volume | One registry on one machine, and you would rather not run a third container with its own keys |

The other pages run RustFS, so they use `s3`; to use AWS S3 under an IAM role instead, see
[Use AWS S3 with a role](#use-aws-s3-with-a-role). Everything else about the registry works the same with either.

## Run with a folder instead of an object store

Leave out the `protostar-objectstore` container, and give the registry a volume and two variables in place of the
three `ObjectStore__ServiceUrl`, `ObjectStore__AccessKey` and `ObjectStore__SecretKey` ones:

```bash
docker run -d --name protostar-registry --network protostar --restart on-failure \
  -p 127.0.0.1:$PORT:8080 \
  -e ASPNETCORE_ENVIRONMENT=Development \
  -e "ConnectionStrings__registrydb=Host=protostar-postgres;Database=registry;Username=registry;Password=try-it;GSS Encryption Mode=Disable" \
  -e ObjectStore__Provider=filesystem \
  -e ObjectStore__Root=/var/lib/protostar-registry/blobs \
  -v protostar-blobs:/var/lib/protostar-registry/blobs \
  -v protostar-home:/home/app \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG
```

That is the trial's command from [Try it on your machine](./try-it-locally.md); on a home server or behind a proxy,
make the same swap in that page's `registry.env` (`ObjectStore__Provider=filesystem`,
`ObjectStore__Root=/var/lib/protostar-registry/blobs`) and add the `-v protostar-blobs:...` option to its
`docker run`. The image makes `/var/lib/protostar-registry/blobs` owned by its user (UID 1654), so a named volume
mounted there is writable. A folder on the host (`-v /srv/protostar-blobs:/var/lib/protostar-registry/blobs`) must
be writable by UID 1654: `sudo chown 1654:1654 /srv/protostar-blobs`.

Each blob is a file whose path below the folder is its key, for example
`transcripts/<owner>/<transcript>/r1/0000000000000000-<id>.jsonl.gz`. Files whose names start with `.` are a put in
progress, or one a crash interrupted; the registry ignores them.

The folder belongs to this registry's database alone, as a bucket does: the orphan sweep deletes blobs the database
does not reference. More than one registry host can use the provider only if every host mounts the same folder.

## If the registry refuses to start on its folder

On its first start the registry writes a hidden file, `.protostar-store-id`, at the root of the folder, holding a
random id, and records the same id in its database. From then on it starts only when the folder's file holds the id the
database recorded. Otherwise it stops with one of these lines, and changes nothing:

- *The folder ObjectStore:Root names has no store marker, but the database holds session content: the volume looks
  unmounted, or this is not the folder this registry wrote to.* The volume did not mount (it was left out of the
  `docker run` or compose file, or a network share dropped), so the registry sees an empty folder on the container's own
  disk. Started there, it would write new sessions where the next container would lose them, and fail to read every
  older one. Mount the registry's folder at `ObjectStore__Root` and start it again.
- *The folder ObjectStore:Root names belongs to another registry database.* The folder was written by a registry with
  a different database: check that this registry has its own volume and its own database.

Only a first start takes a folder without asking: a database that has never recorded a folder, with no sessions, beside a
folder with no blobs. Once the database has recorded its folder, an empty folder without the file is refused too, even
before anyone has backed up a session, because that is what an unmounted volume looks like.

When the folder is the right one on purpose, because you copied blobs into it from a bucket or a backup, or restored the
database from a dump taken before the folder had its file, tell the registry so: run the image once with the argument
`adopt-object-store-folder`: the registry's own `docker run` command with `--rm` in place of `-d`, `--name`, `-p` and
`--restart`, so it has the same variables and volumes. On a home server:

```bash
cd ~/protostar-registry && . ./settings.sh
docker stop protostar-registry && docker rm protostar-registry
docker run --rm --network protostar \
  --env-file registry.env \
  --env-file token-certs/passwords.env \
  -v "$PWD/tls/tls.pfx:/tls/tls.pfx:ro" \
  -v "$PWD/token-certs:/token-certs:ro" \
  -v protostar-blobs:/var/lib/protostar-registry/blobs \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG adopt-object-store-folder
```

Then start the registry as usual.

It writes a new id into the folder and the database. It is a command and not a setting so that it cannot be left on
and wave through the next unmounted volume.

## Use AWS S3 with a role

The `s3` provider's defaults suit a store beside the registry: static keys, the bucket in the path, and the bucket
created on first use. On AWS S3 under an IAM role (a Lambda function's, an EC2 instance's, an ECS task's) change three
things:

```bash
ObjectStore__Provider=s3
ObjectStore__Region=eu-west-2            # the bucket's region; no ObjectStore__ServiceUrl means AWS itself
ObjectStore__Bucket=my-protostar-registry
ObjectStore__ForcePathStyle=false        # AWS's own addressing, the bucket in the host name
ObjectStore__CreateBucket=false          # the bucket is made beforehand, by you or Terraform
# no ObjectStore__AccessKey or ObjectStore__SecretKey
```

With no keys the registry takes its credentials the way any AWS SDK does: the role, `AWS_*` variables or a profile.
Setting only one of the two keys refuses to start.

With `ObjectStore__CreateBucket=false` the registry makes no bucket-level call at all, so the role needs only these,
on the bucket and its objects:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow", "Action": "s3:ListBucket", "Resource": "arn:aws:s3:::my-protostar-registry" },
    { "Effect": "Allow", "Action": ["s3:GetObject", "s3:PutObject", "s3:DeleteObject"], "Resource": "arn:aws:s3:::my-protostar-registry/*" }
  ]
}
```

Create the bucket before the registry stores anything; until it exists every session upload fails. Leave
`ObjectStore__CreateBucket` at `true` only when the role may create buckets and you want the registry to.

## Back it up

Back up the folder where [Back up](./maintain.md#back-up) copies the object store's volume. With a named volume,
while the registry keeps running:

```bash
docker run --rm -v protostar-blobs:/data:ro -v "$PWD":/backup -e OWNER="$(id -u):$(id -g)" alpine \
  sh -c 'tar czf /backup/objectstore.tgz -C /data . && chown "$OWNER" /backup/objectstore.tgz'
```

A blob is written once under a new name and never changed, so a copy taken while the registry runs holds every blob
whole; take the database dump first, so every blob it references is already there. To restore, unpack the archive
into an empty `protostar-blobs` volume in place of the object store's.

## Move from one provider to the other

The keys are the same in both, so moving is a copy: every object in the bucket becomes the file at the same path in
the folder, or the other way round. Stop the registry first, so nothing is written during the copy, and start it
with the new provider's variables after.

From RustFS (the `protostar-objectstore` container, bucket `protostar-registry`) to a folder, with the AWS CLI image
on the same Docker network:

```bash
docker stop protostar-registry
docker run --rm --network protostar \
  -e AWS_ACCESS_KEY_ID=try-it-access -e AWS_SECRET_ACCESS_KEY=try-it-secret -e AWS_DEFAULT_REGION=us-east-1 \
  -v protostar-blobs:/var/lib/protostar-registry/blobs \
  amazon/aws-cli --endpoint-url http://protostar-objectstore:9000 \
  s3 sync s3://protostar-registry /var/lib/protostar-registry/blobs
docker run --rm -v protostar-blobs:/data alpine chown -R 1654:1654 /data
```

The `chown` hands the copied files to the registry's user, since the AWS CLI wrote them as root. Then remove the
old registry container (`docker rm protostar-registry`), adopt the folder, since the registry refuses a folder of blobs
it did not write ([If the registry refuses to start](#if-the-registry-refuses-to-start-on-its-folder)):

```bash
docker run --rm --network protostar \
  -e "ConnectionStrings__registrydb=Host=protostar-postgres;Database=registry;Username=registry;Password=try-it;GSS Encryption Mode=Disable" \
  -e ObjectStore__Provider=filesystem -e ObjectStore__Root=/var/lib/protostar-registry/blobs \
  -v protostar-blobs:/var/lib/protostar-registry/blobs \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG adopt-object-store-folder
```

and start it as in [Run with a folder](#run-with-a-folder-instead-of-an-object-store). The other way,
from a folder to a bucket, swap the two arguments and leave out the in-progress files:

```bash
docker run --rm --network protostar \
  -e AWS_ACCESS_KEY_ID=try-it-access -e AWS_SECRET_ACCESS_KEY=try-it-secret -e AWS_DEFAULT_REGION=us-east-1 \
  -v protostar-blobs:/var/lib/protostar-registry/blobs:ro \
  amazon/aws-cli --endpoint-url http://protostar-objectstore:9000 \
  s3 sync /var/lib/protostar-registry/blobs s3://protostar-registry --exclude '.*' --exclude '*/.*'
```

Use your own keys, endpoint and bucket; for AWS S3 itself, leave out `--endpoint-url`. `s3 sync` creates no bucket:
start the registry once with `s3` first (it creates its bucket unless `ObjectStore__CreateBucket` is `false`), or make
the bucket yourself. Any tool that copies
objects by key works as well, `rclone` for example. A copied blob may get the copy's time as its modification time;
that only makes the orphan sweep wait one more grace period (24 hours) before it deletes an orphan among them.

The `--exclude` options also leave out the folder's `.protostar-store-id`, which means nothing to a bucket. Moving
back to a folder later is the first direction again, adoption included.

Keep the old bucket or folder until you have read a few sessions back from the new one (`protostar session show`),
then remove it.
