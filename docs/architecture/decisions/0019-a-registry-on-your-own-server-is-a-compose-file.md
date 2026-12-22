# 0019. A registry on your own server is a Compose file the AppHost publishes

- **Status:** Accepted 2026-12-21
- **Date:** 2026-12-21
- **Extends:** ADR 0013 (the folder for content), ADR 0016 (an object store belongs to one database), ADR 0017 (the sign-in chosen by address).

## Context

The home server guide was nine steps and 79 lines of commands: a certificate, two token keys, three passwords, a settings file of 17 lines
and three `docker run` commands. Most of it made something the registry or a proxy can make itself. Similar tools ask for an address.

The owner decided how to get there: not a script of ours that people have to run, but an architecture they can read and run with the tool they
already have. On one server that tool is Docker Compose.

## Decision

**The way in is `deploy/compose/compose.yaml` and a `.env` with two values,** started with `docker compose up -d --wait`: `REGISTRY_HOST`, the name or address people use,
and `POSTGRES_PASSWORD`. Upgrading, backing up and restoring are Compose's, `pg_dump`'s and `tar`'s own commands. `scripts/registry.sh` goes on working for registries set
up the old way and does not learn this layout.

**1. The registry makes its own token keys.** `OpenIddict__KeysFolder` names a folder. With no certificate configured, the first start makes both there. A configured
certificate wins, so AWS changes nothing, and without either the registry refuses to start as before.

- *One set.* The two files are written to a folder of their own, which is renamed to `current`. The file system refuses the rename when `current` is there, so of
  several instances exactly one makes the keys. .NET's `File.Move` without overwriting does not decide this: with 8 threads, 896 of 3,000 rounds had more or fewer than one winner.
- *Never by surprise.* New keys sign everybody out, so they are made only for a database without accounts. Otherwise the registry stops and says what to restore, and
  `make-token-keys` is the operator's way past it. It is a command, not a setting, so it cannot be left on.
- *No password on the files.* It would be kept beside them. Only the registry's user (UID 1654) can read them. A backup holds them, so a backup is a secret.

**2. The Compose file is the AppHost's publish mode,** through Aspire.Hosting.Docker. `scripts/compose-file.sh` writes it, and CI fails when the committed file is not what the
AppHost publishes. A release changes the image tag in it (release-please, with `version.txt`, which the AppHost reads) and carries the file.

The published resources are their own, not the local stack's. What Aspire makes of the local stack has its dashboard on a published port, a variable for the image, seven
variables for one connection string, volumes named after a hash of the checkout's path, and `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, which makes a registry believe
forwarded headers from anybody. The Postgres version is shared. Aspire's model has no comments and writes everything in its long form, so a last pipeline step
shortens the text and adds the comments, and fails when a line it comments on is gone.

**3. Three containers: the registry, Postgres and Caddy.** Session content is in a folder (ADR 0013), in one volume with the token keys, so that nobody backs up one without the other.
An S3 store is settings in `compose.override.yaml`.

**4. Caddy does HTTPS,** with one configuration for every address:

- *A public name:* Caddy gets the certificate and renews it.
- *An IP address, or a name ending in `.local`, `.internal` or `.home.arpa`:* Caddy makes the certificate with an authority of its own. A name it does not know to be private, such
  as `registry.lan`, needs a third value, `CERTIFICATE=internal`. Guessing would hide that a public name failed.
- *The key stays the same* (`reuse_private_keys`). Those certificates last 12 hours, and the CLI remembers a key by the SHA-256 of its SubjectPublicKeyInfo. `certificate-fingerprint`
  prints that in the CLI's form. The key is in Caddy's volume, which therefore belongs in a backup.
- *An IP address in `default_sni`,* because a client that connects to an address sends no server name.
- *Behind a proxy of their own,* `deploy/compose/behind-proxy.yaml`, as an override file, leaves Caddy out and publishes the registry on loopback.

**The registry believes no forwarded header here.** It names itself by `PublicOrigin`, so scheme and host come from no request, and nothing in it decides by a client's
address. Trusting Caddy would need a fixed subnet, which can collide with the person's own network, for a client address in traces. Somebody who wants that
sets `ForwardedHeaders__KnownProxies` or `__KnownNetworks`.

**5. The address decides how people sign in** (ADR 0017): a passkey for a name, a password for an IP address. New here: a name that only a private network knows gets both. No public
authority certifies it, a browser refuses passkeys while it does not trust the certificate, and the registry cannot see whether it does.

## Consequences

- Without a checking script, a mistake shows where it happens: a missing value stops Compose, a value that is not a host name stops the registry with a message that names
  `PublicOrigin`, a busy port is Docker's error, and a name that does not lead here is in Caddy's log. Caddy starts after the registry is healthy, so a wrong value asks no authority for a certificate.
- `POSTGRES_PASSWORD` counts only when the volume is new. A lost `.env` is a password to reset in Postgres.
- The folder's name is the project's name, and so the volumes'. Moving to a folder with another name starts an empty registry; the old volumes are still there.
- A file from before a release does not have that release's changes, so upgrading is downloading the new one. People's own changes belong in `compose.override.yaml`.
- An Aspire upgrade can change the published text. The drift check shows it as a diff in the pull request.

## Options considered

- **A script that asks for the address and makes the rest.** The first plan, dropped by the owner's decision above: people would run our script instead of reading an architecture.
- **A hand-written Compose file.** Shorter to make. Its versions drift from the ones developed against, which is what the old example did.
- **`:latest` in the Compose file.** Pulling an image for another reason would migrate the database, and going back needs a backup.
- **One value.** Postgres is reachable only from the project's network and could trust it. A generated password costs a line and does not depend on that.
- **A certificate made by us,** self-signed for two years. It needs a command to renew it, and Caddy already does this.
- **Token keys in the database.** Then whoever reads a database dump can sign tokens.
