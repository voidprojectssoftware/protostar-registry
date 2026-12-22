---
sidebar_position: 5
title: How to migrate the database as its own step
sidebar_label: Migrate as a separate step
---

# How to migrate the database as its own step

The registry changes its database by itself when it starts, which suits one container. Do this instead when a pipeline or a Kubernetes Job runs the change, or
when somebody reads the SQL first.

## Tell the registry only to check

```
Database__Migrate=validate
```

It then starts only on a database that is up to date. Otherwise it names the pending migrations and exits with code 1, having changed nothing.

## Run the change

[Back up the database](../back-up-and-restore.md) first. Then run the new release's image with `migrate`. It needs `ConnectionStrings__registrydb` and, although it signs nothing, the
[token certificates](./token-keys.md), without which the image does not start. On a server set up from [the home network guide](../home-server.md):

```bash
cd ~/protostar-registry
docker run --rm --network protostar \
  --env-file registry.env --env-file token-certs/passwords.env \
  -v "$PWD/token-certs:/token-certs:ro" \
  ghcr.io/voidprojectssoftware/protostar-registry:<tag> migrate
```

**If somebody has to read the SQL first,** add `--script` to that command and send its output to a file: `... migrate --script > upgrade.sql`. This changes nothing. After the review, run the
file with `psql`:

```bash
docker exec -i protostar-postgres psql -U registry -d registry < upgrade.sql
```

The script can be run twice without harm.

Then start the new release.

## In Kubernetes, with Helm

Run `migrate` as a hook before the new pods start:

```yaml
apiVersion: batch/v1
kind: Job
metadata:
  name: protostar-registry-migrate
  annotations:
    "helm.sh/hook": pre-install,pre-upgrade
    "helm.sh/hook-weight": "0"
    "helm.sh/hook-delete-policy": before-hook-creation,hook-succeeded
spec:
  backoffLimit: 1
  template:
    spec:
      restartPolicy: Never
      containers:
        - name: migrate
          image: ghcr.io/voidprojectssoftware/protostar-registry:{{ .Values.image.tag }}
          args: ["migrate"]
          envFrom:
            - secretRef:
                name: protostar-registry   # ConnectionStrings__registrydb, and each certificate's __Base64 and __Password
```

And on the registry's Deployment:

```yaml
          env:
            - name: Database__Migrate
              value: validate
```

Helm waits for the Job before it changes the Deployment.

## If something else manages the schema entirely

Set `Database__Migrate=off`. The registry then does not look at the schema at all, and does not refuse a database that a newer release changed. Stop the
old instances before you migrate, since nothing stops their cleaning either, and run `compact-sessions` and `sweep-orphan-blobs` only from the release the schema belongs to.
