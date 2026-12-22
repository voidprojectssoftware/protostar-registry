---
sidebar_position: 1
title: How to choose where session content is stored
sidebar_label: Choose where content is stored
slug: /self-hosting/object-store
---

# How to choose where session content is stored

Session content is kept outside Postgres, in one of two places:

| `ObjectStore__Provider` | Content is in | Choose it when |
|---|---|---|
| `s3`, the default | Any S3-compatible store: RustFS or MinIO beside the registry, AWS S3, Cloudflare R2, Backblaze B2, Wasabi, or Google Cloud Storage through its S3 interoperability | You have such a store, you want the cloud to keep the content, or several hosts serve one registry |
| `filesystem` | A folder, usually a Docker volume | One registry on one machine, and you want one container fewer |

The guides for running a registry use `s3` with RustFS. Everything else works the same with either.

## Run with a folder instead of an object store

Do this as you set the registry up. To change a registry that has sessions, see [Move from one provider to the other](#move-from-one-provider-to-the-other).

1. In `registry.env`, put these in place of the three `ObjectStore__` lines:
   ```
   ObjectStore__Provider=filesystem
   ObjectStore__Root=/var/lib/protostar-registry/blobs
   ```
2. Do not start `protostar-objectstore`.
3. Add a volume to the registry's `docker run` command:
   ```
   -v protostar-blobs:/var/lib/protostar-registry/blobs
   ```

**If you use a folder on the host** and not a named volume, let the registry's user write to it: `sudo chown 1654:1654 /srv/protostar-blobs`.

**If several hosts serve the registry,** every one has to mount the same folder. The folder belongs to this registry's database alone.

`registry.sh` does not know about this volume, so [back up](../back-up-and-restore.md#back-up) and [upgrade](../maintain.md#upgrade-by-hand) by hand.

## If the registry refuses to start on its folder or bucket

The registry starts only on a store that carries its own database's mark, a file named `.protostar-store-id`
([why](../../explanation/keeping-data-safe.md#why-a-store-belongs-to-one-database)). Otherwise it stops with one of these lines, and deletes nothing:

- *... has no store marker, and this database has used a marked one before.* A folder: the volume did not mount (it was left
  out of the `docker run` or compose file, or a network share dropped), so the registry sees an empty folder on the
  container's own disk. Mount the registry's folder at `ObjectStore__Root` and start it again. A bucket: it was emptied,
  restored without its marker, or `ObjectStore__Bucket` or `ObjectStore__ServiceUrl` names another one.
- *... has no store marker, and it holds blobs while this database references no session content.* Check the connection
  string: this is usually an empty database beside a registry's real store.
- *... has no store marker, and it holds only 0 of 10 blobs checked of those this database references.* The database has
  sessions and they are not in this folder or bucket. Check the `ObjectStore__*` settings.
- *... belongs to another registry database.* Another registry uses it, so give this one its own. Or this database was
  restored from a backup taken before the store had its marker.
- *The store marker ... could not be read.* The object store is not running, does not exist, or refused the credentials. The
  registry waits up to 30 seconds for a store that is still starting, then exits, and the container's restart policy tries again.

A registry from before the mark existed takes its bucket by itself when you upgrade it. The exception is one whose people have stored no session, or deleted all of them, while the bucket
still holds something: adopt the bucket, as below.

### Take a folder or bucket on purpose

When the store is the right one, because you copied the blobs into it, restored it without its marker, or restored the
database from a dump taken before the marker, tell the registry so: run the image once with the argument
`adopt-object-store`, with the registry's own settings. **Check first that no other registry uses it:** that registry then refuses to
start, and this one's sweep deletes what its own database does not reference. Use the registry's own `docker run` command
with `--rm` in place of `-d`, `--name`, `-p` and `--restart`, so it has the same variables and volumes. On a home server:

```bash
cd ~/protostar-registry && . ./settings.sh
docker stop protostar-registry && docker rm protostar-registry
docker run --rm --network protostar \
  --env-file registry.env \
  --env-file token-certs/passwords.env \
  -v "$PWD/tls/tls.pfx:/tls/tls.pfx:ro" \
  -v "$PWD/token-certs:/token-certs:ro" \
  -v protostar-blobs:/var/lib/protostar-registry/blobs \
  ghcr.io/voidprojectssoftware/protostar-registry:$TAG adopt-object-store
```

Leave out the `protostar-blobs` volume when the registry uses a bucket. The command says how many of the blobs it checked are there. Then start the registry as usual.

### Make a second environment from a copy

A copied bucket and a copied database carry the original's mark. The second registry would therefore also start on the **original** bucket if a setting still named it, and delete
from it. So run `adopt-object-store` against the copied bucket and the copied database before the second registry serves. After that, each registry refuses the other's bucket.

On a bucket that keeps old versions, only the marker's current version counts. Do not give the bucket a lifecycle rule that
expires current objects: it would remove the marker, and the sessions with it. Expiring noncurrent versions is fine.

## Use AWS S3 with a role

For a registry that runs under an IAM role, such as an EC2 instance's or an ECS task's:

```bash
ObjectStore__Provider=s3
ObjectStore__Region=eu-west-2            # the bucket's region; no ObjectStore__ServiceUrl means AWS itself
ObjectStore__Bucket=my-protostar-registry
ObjectStore__ForcePathStyle=false        # AWS's own addressing, the bucket in the host name
ObjectStore__CreateBucket=false          # the bucket is made beforehand, by you or Terraform
# no ObjectStore__AccessKey or ObjectStore__SecretKey
```

Without keys, the registry uses the role, `AWS_*` variables or a profile, as any AWS SDK does. The role needs this and nothing more:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow", "Action": "s3:ListBucket", "Resource": "arn:aws:s3:::my-protostar-registry" },
    { "Effect": "Allow", "Action": ["s3:GetObject", "s3:PutObject", "s3:DeleteObject"], "Resource": "arn:aws:s3:::my-protostar-registry/*" }
  ]
}
```

Create the bucket first. The registry refuses to start on one that does not exist. To have the registry create it, leave out `ObjectStore__CreateBucket` and allow the role `s3:CreateBucket` too.

## Back it up

[How to back up and restore a registry](../back-up-and-restore.md) covers both a folder and an object store. For a bucket in the cloud, use the cloud's own copies or versions, and
take the database's dump first.

## Move from one provider to the other

Moving is a copy: every object in the bucket becomes the file at the same path in the folder, or the other way round. The registry has to be stopped while you copy.

### From RustFS to a folder

1. Stop the registry, and copy the bucket with the AWS CLI's image. The keys are `RUSTFS_ACCESS_KEY` and `RUSTFS_SECRET_KEY` in `registry.env`:
   ```bash
   cd ~/protostar-registry && . ./settings.sh
   docker stop protostar-registry && docker rm protostar-registry
   docker run --rm --network protostar \
     -e AWS_ACCESS_KEY_ID=<access key> -e AWS_SECRET_ACCESS_KEY=<secret key> -e AWS_DEFAULT_REGION=us-east-1 \
     -v protostar-blobs:/var/lib/protostar-registry/blobs \
     amazon/aws-cli --endpoint-url http://protostar-objectstore:9000 \
     s3 sync s3://protostar-registry /var/lib/protostar-registry/blobs
   docker run --rm -v protostar-blobs:/data alpine chown -R 1654:1654 /data
   ```
   The last line gives the files to the registry's user.
2. Change `registry.env` as in [Run with a folder](#run-with-a-folder-instead-of-an-object-store).
3. [Adopt the folder](#take-a-folder-or-bucket-on-purpose). The copy brought the bucket's mark with it. Adopting gives the folder its own, so that the registry cannot start on the old bucket by mistake.
4. Start the registry with the folder's volume.

### From a folder to a bucket

1. Make the bucket if it does not exist: `s3 mb s3://protostar-registry` with the same image and options as below.
2. Stop the registry and copy, leaving out the mark and files that were being written:
   ```bash
   docker run --rm --network protostar \
     -e AWS_ACCESS_KEY_ID=<access key> -e AWS_SECRET_ACCESS_KEY=<secret key> -e AWS_DEFAULT_REGION=us-east-1 \
     -v protostar-blobs:/var/lib/protostar-registry/blobs:ro \
     amazon/aws-cli --endpoint-url http://protostar-objectstore:9000 \
     s3 sync /var/lib/protostar-registry/blobs s3://protostar-registry --exclude '.*' --exclude '*/.*'
   ```
   For AWS S3 itself, leave out `--endpoint-url`.
3. Put the `s3` settings in `registry.env`, adopt the bucket, and start the registry.

Any tool that copies objects by key will do, `rclone` for example. A copied piece may get a new date. That only makes the sweep wait a day longer before it deletes one that nothing uses.

Keep the old bucket or folder until you have read a few sessions back from the new one (`protostar sessions show`),
then remove it.
