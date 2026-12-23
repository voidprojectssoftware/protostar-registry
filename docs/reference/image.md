---
sidebar_position: 3
title: The image, its addresses and its data
---

# The image, its addresses and its data

## The image

`ghcr.io/voidprojectssoftware/protostar-registry`, built from the
[`Dockerfile`](https://github.com/voidprojectssoftware/protostar-registry/blob/main/Dockerfile) at the repository root for
`linux/amd64` and `linux/arm64`. Each tag names both, and Docker pulls the one for the machine.

| Tag | Made when | Moves? |
|---|---|---|
| `:vX.Y.Z` | release `vX.Y.Z` is published | no |
| `:latest` | the same | yes, to the newest release |
| `:edge` | a code change is merged to `main` | yes, to the tip of `main` |
| `:sha-<short>` | the same. `<short>` is the first 7 characters of the commit | no |

Releases up to and including v0.7.0, and `:sha-` tags from before arm64 was added, are `linux/amd64` only.

| Property | Value |
|---|---|
| User | `app`, UID 1654, not root |
| Port | 8080, plain HTTP |
| Environment | `ASPNETCORE_ENVIRONMENT=Production` |
| Health check | `/health` on port 8080, every 30 seconds |
| Writable folder for session content | `/var/lib/protostar-registry/blobs` |
| Exit code when it cannot start | 1 for a refusal the registry explains in its log (an unknown `Database:Migrate`, a newer schema). 70 for an exception it did not handle, logged as `Unhandled exception.` with the message and stack trace; before registry#330 that exited 139 (134 outside a container), which reads as a crash in native code |

The [Compose example](https://github.com/voidprojectssoftware/protostar-registry/blob/main/docs/deploy/docker-compose.example.yml) runs it with
Postgres 18 and RustFS 1.0.5, the versions it is developed against.

## Machines it runs on

| Machine | Status |
|---|---|
| Linux on x86-64 (amd64), Docker Engine | Tested. The guides are written for it. |
| Linux on arm64 (Raspberry Pi 4 or 5, Graviton, Ampere), Docker Engine | From the release after v0.7.0. Tested on every build with Postgres and the object store on an arm64 machine; not tested on a Raspberry Pi. |
| Windows 10 or 11, Docker Desktop with WSL 2 | Not tested, expected to work from a WSL 2 shell. |
| macOS on Intel, Docker Desktop | Not tested, expected to work: the same amd64 image. |
| macOS on Apple Silicon, Docker Desktop | Not tested, expected to work from the release after v0.7.0. |

On arm64, v0.7.0 and older run only under emulation (Docker Desktop, with a warning), or fail with `exec format error` on Linux without QEMU.
The registry with Postgres and RustFS uses about 200 MB of memory when idle, and their images about 1.5 GB of disk.

## Releases and versions

Releases are listed at [github.com/voidprojectssoftware/protostar-registry/releases](https://github.com/voidprojectssoftware/protostar-registry/releases).
This prints the newest one's tag:

```bash
curl -fsSL https://api.github.com/repos/voidprojectssoftware/protostar-registry/releases/latest | grep -m1 '"tag_name"' | cut -d'"' -f4
```

A running registry gives its version at `/v1/meta`. The CLI is released separately, and any CLI works with any registry that serves
[what the CLI needs](../explanation/how-it-works.md#the-registry-and-the-cli-have-their-own-versions).

## Addresses

| Address | Answers |
|---|---|
| `/v1/...` | The API |
| `/v1/meta` | Public. The version, the API majors, the [capabilities](./capabilities.md) and the request limits |
| `/mcp` | The MCP server |
| `/login`, `/join`, `/account`, `/recover`, `/invites`, `/client-consents` | The pages people open in a browser |
| `/connect/authorize` | OAuth 2 authorization |
| `/connect/token` | Exchanges a code or a refresh token for tokens |
| `/connect/userinfo` | The user behind an access token |
| `/connect/logout` | Ends the browser's session |
| `/signin-github` | Where GitHub sends people back |
| `/.well-known/openid-configuration`, `/.well-known/oauth-authorization-server` | The discovery document |
| `/.well-known/jwks` | The public signing key |
| `/health` | `Healthy` with `200` when the registry and its database connection are up, otherwise `503`. One word, no details |
| `/alive` | `Healthy` with `200` while the process runs. Does not look at the database |
| `/scalar/v1`, `/openapi/v1.json` | An interactive API reference and its document. In `Development` only |

With an [origin secret](./settings.md#address-and-proxy), every address but `/alive` needs the header, `/health` included. With a
[sign-in key](./settings.md#sign-in), `/health` also needs an access token (`Authorization: Bearer protostar_pat_...`, read-only will do) and answers
`401` without one. The image's own health check sends neither.

## Data that must persist

| What | Where | If it is lost |
|---|---|---|
| The database | A volume at `/var/lib/postgresql` in the Postgres container. Postgres 18 keeps its files in `18/docker` below that | Everything |
| Session content | RustFS's volume at `/data`, your bucket, or the folder `ObjectStore__Root` names | Every backed-up session's content |
| The token certificates | Two PFX files and their passwords, such as `token-certs/` | Everyone signs in again |
| The sign-in key, if there is one | Your secret store or settings file | Browsers are signed out, and every access token is refused |
| The TLS certificate, if the registry serves HTTPS itself | `tls/` on a home server | Every machine has to trust a new one |

The keys that protect browser sign-ins are in the database, in `DataProtectionKeys`, encrypted with the token encryption certificate. A registry with a
sign-in key does not use them. The registry's own container holds nothing. A volume at `/home/app/.aspnet/DataProtection-Keys`, from older
instructions, is no longer used.

Upgrading from a release that kept those keys in that volume signs browsers out once. Losing the table, or the encryption certificate that opens it, does
the same.

### Inside the folder or bucket

A piece of a session has the key `transcripts/<owner>/<transcript>/r<revision>/<offset>-<id>.jsonl.zst`. In a folder, that is the file's path. Pieces from before zstd
end in `.jsonl.gz`. A piece is written once under a new name and never changed.

In a folder, a file whose name starts with `.` is one being written, or one that a crash interrupted. The registry ignores it. `.protostar-store-id`, at the root of the folder
or bucket, holds the random id that ties it to its database.
