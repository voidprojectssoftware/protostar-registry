# Running the registry in production

Setting one up for the first time? [Self-hosting the registry](../self-hosting/index.md) has a step-by-step path
for each situation. This page is the reference those paths link to.

This is the contract between the registry image and whatever runs it. The reference deployment is
[`docker-compose.example.yml`](docker-compose.example.yml): the API, Postgres 18 and RustFS 1.0.5 (the same
versions the Aspire AppHost runs in development), with TLS terminated at a reverse proxy in front.

Running it on AWS Lambda behind CloudFront instead? [Running the registry on AWS Lambda](./aws-lambda.md) lists the
value each setting takes there.

```
browser / CLI --https--> reverse proxy (TLS, e.g. Nginx Proxy Manager) --http--> api:8080 --> postgres:5432
                                                                                          \-> objectstore:9000 (S3)
```

## The image

`ghcr.io/voidprojectssoftware/protostar-registry`, built from the [`Dockerfile`](https://github.com/voidprojectssoftware/protostar-registry/blob/main/Dockerfile) at the
repository root for `linux/amd64` and `linux/arm64`: each tag below names both, and Docker pulls the one for
the host. Releases up to and including v0.7.0, and `:sha-<short>` tags pushed before arm64 was added, are
`linux/amd64` only ([What it runs on](../self-hosting/index.md#what-it-runs-on)).

| Tag | Pushed when | Moves? |
|---|---|---|
| `:vX.Y.Z` | release-please creates release `vX.Y.Z` (`release-please.yml`) | no |
| `:latest` | the same release | yes, to the newest release |
| `:edge` | every code change merged to `main` (`edge.yml`) | yes, to the tip of `main` |
| `:sha-<short>` | the same push to `main`, `<short>` being the first 7 characters of the commit | no |

Pin a deployment to `:vX.Y.Z` (or `:sha-<short>` to run something unreleased); `:latest` and `:edge` are for
trying things. The running version is `GET /v1/meta`'s `version`.

The image runs as the base image's non-root `app` user (UID 1654), listens on plain HTTP port 8080, defaults to
`ASPNETCORE_ENVIRONMENT=Production`, and has a `HEALTHCHECK` on `/health`.

## Environment variables

ASP.NET Core maps `__` in a variable name to a configuration section (`ObjectStore__Bucket` is
`ObjectStore:Bucket`). "Required" means the registry refuses to start, or cannot do its job, without it.

### Host

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | yes (image default) | Must be `Production`. Anything but `Development` requires the token certificates below and never offers the dev sign-in. | `Production` |
| `ASPNETCORE_HTTP_PORTS` | no (image default `8080`) | The plain-HTTP port inside the container. Publish it on the host and point the proxy at it. | `8080` |
| `ASPNETCORE_URLS` | no | Overrides `ASPNETCORE_HTTP_PORTS` when set. Leave it unset unless you need to bind a specific address. | `http://+:8080` |

### Database

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `ConnectionStrings__registrydb` | yes | Npgsql connection string for Postgres. The database must exist; the registry creates and migrates its tables. Add `GSS Encryption Mode=Disable`: the image has no Kerberos library, and Npgsql logs a load error when it tries GSS without one. | `Host=postgres;Port=5432;Database=registry;Username=registry;Password=...;GSS Encryption Mode=Disable` |
| `Database__Migrate` | no (default `apply`) | What the registry does about its schema when it starts: `apply` pending migrations, `validate` (start only when none is pending), or `off` (do not look). See [Migrations](#migrations). | `apply` |
| `Startup__Checks` | no (default `start`) | When the registry checks its schema and that its object store is its own: at `start`, exiting when it refuses, or on `first-use`, for [AWS Lambda](./aws-lambda.md#startup-checks). | `start` |

### Object store (see ADR 0001 and ADR 0013)

Transcript content lives in an S3-compatible object store (`s3`, the default) or in a folder (`filesystem`).
[Choose where session content is stored](../self-hosting/object-store.md) says which to pick and how to move between them.

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `ObjectStore__Provider` | no (default `s3`) | `s3` for any S3-compatible store, or `filesystem` for a folder. Any other value refuses to start. | `filesystem` |
| `ObjectStore__Root` | for `filesystem` | The folder blobs are stored in. The image makes `/var/lib/protostar-registry/blobs` writable by its user; mount a volume there. It must belong to this database alone, as a bucket must, and every registry host must see the same folder. The registry refuses to start on a folder it did not write to, such as an unmounted volume ([object store](../self-hosting/object-store.md#if-the-registry-refuses-to-start-on-its-folder-or-bucket)). | `/var/lib/protostar-registry/blobs` |
| `ObjectStore__ServiceUrl` | for `s3`, unless AWS S3 | The store's base URL. Empty means AWS S3 itself, chosen by `ObjectStore__Region`. | `http://objectstore:9000` |
| `ObjectStore__AccessKey` | for `s3` with static keys | Access key. For RustFS, the `RUSTFS_ACCESS_KEY` it was started with. Leave it and `ObjectStore__SecretKey` both empty to use the AWS SDK's default credential chain (an AWS role, `AWS_*` variables, a profile). One without the other refuses to start. | 24 random characters |
| `ObjectStore__SecretKey` | for `s3` with static keys | Secret key. For RustFS, `RUSTFS_SECRET_KEY`. Set with `ObjectStore__AccessKey`, or neither. | 48 random characters |
| `ObjectStore__Bucket` | no (default `protostar-registry`) | `s3` only. Bucket for transcript content. Created on first use if missing, unless `ObjectStore__CreateBucket` is `false`. It must belong to this database alone (the orphan sweep deletes blobs this database does not reference): the registry keeps a marker in it and refuses to start on another database's bucket ([object store](../self-hosting/object-store.md#if-the-registry-refuses-to-start-on-its-folder-or-bucket)). | `protostar-registry` |
| `ObjectStore__CreateBucket` | no (default `true`) | `s3` only. Whether the registry creates its bucket on first use. `false` for a bucket something else owns: the registry then makes only object calls (put, get, list and delete objects), so a role with `s3:GetObject`, `s3:PutObject`, `s3:DeleteObject` and `s3:ListBucket` is enough, and the bucket must exist before it starts. | `false` on AWS |
| `ObjectStore__ForcePathStyle` | no (default `true`) | `s3` only. Whether the bucket goes in the path (`host/bucket/key`), as RustFS and other self-hosted stores expect. `false` on AWS S3, whose default is the bucket in the host name. | `false` on AWS |
| `ObjectStore__Region` | no (default `us-east-1`) | `s3` only. Signing region, and with no `ObjectStore__ServiceUrl` the AWS region the bucket is in. Irrelevant to RustFS. | `us-east-1` |
| `ObjectStore__OrphanSweepEnabled` | no (default `true`) | Whether this instance sweeps orphaned transcript chunks. Leave on. | `true` |
| `ObjectStore__OrphanSweepInterval` | no (default `06:00:00`) | How often the sweep runs. | `06:00:00` |
| `ObjectStore__OrphanSweepGrace` | no (default `1.00:00:00`) | How old an unreferenced blob must be before it is deleted. | `1.00:00:00` |

**A sweep with nothing to compare against deletes nothing.** When the database references no transcript chunk at all but
the store holds chunk blobs older than the grace period, the likely cause is a connection string or `ObjectStore__*`
settings that name the wrong database or store. The sweep then stops with one warning on each pass, and
`sweep-orphan-blobs` (one pass on demand, then exit) exits with code 1. The cost: a registry whose last session was
deleted keeps any orphans left in the store until it stores a session again. This catches only a database with no
sessions. A registry pointed at a store that is not its database's does not start at all, and neither does a command,
whatever `Database__Migrate` says ([ADR 0016](../architecture/decisions/0016-an-object-store-belongs-to-one-database.md)). That
also means the registry needs its object store to start: it waits up to 30 seconds for one that does not answer, then exits.

### Reprocessing

When a release improves how the registry reads sessions (a parser or redaction fix), stored sessions are reread
from the object store so listings, reads and search improve without anyone re-uploading or upgrading the CLI. A
pass runs at startup and then hourly; a pass with nothing to do is a few cheap queries. To run one on demand and
exit, without serving: `dotnet Protostar.Registry.Api.dll reparse-sessions` (`reindex-search` is the same pass).

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `Reprocessing__Enabled` | no (default `true`) | Whether this instance runs the pass in the background. Leave on. | `true` |
| `Reprocessing__Interval` | no (default `01:00:00`) | Time between passes. | `01:00:00` |
| `Reprocessing__BatchSize` | no (default `20`) | Transcripts per batch. Memory does not depend on it: one chunk (at most 16 MiB) is read at a time. | `20` |
| `Reprocessing__BatchPause` | no (default `00:00:02`) | Pause after each full batch, so a large backlog does not hold the database and store continuously. | `00:00:02` |

### Compaction

Sessions are stored as zstd (ADR 0014). A hook push stores each turn as a small chunk of its own; compaction stores a
session's small chunks together as blobs of up to 16 MiB, where zstd finds far more to remove, and deletes the blobs it
replaced. Events start it, on one background worker, never a timer: a push that says the session ended (the CLI sends
`Protostar-Session-Ended: true`), an append that leaves 32 loose chunks or 8 MiB of them, and the registry's start,
which picks up whatever a restart lost. Chunks keep their offsets and hashes; only where their bytes live changes. It
never touches the gzip chunks a registry before registry#201 stored. To recompress those and compact every session
now, and exit: `dotnet Protostar.Registry.Api.dll compact-sessions`.

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `Compaction__Enabled` | no (default `true`) | Whether this instance compacts sessions as events arrive. Off, sessions stay a blob per chunk until `compact-sessions`. | `true` |
| `Compaction__BatchSize` | no (default `100`) | Transcripts read per query when looking for work (at start, and in `compact-sessions`). Memory does not depend on it: one blob (at most 16 MiB raw) is rewritten at a time. | `100` |

### Upload limits

The largest request body each upload route takes, in bytes (registry#254). Unset, each is the bound the registry always
had. Lower them when something in front of the registry takes less, so a request too big for it is refused by the
registry with `413` and a problem a client understands, instead of failing at the front door. `GET /v1/meta` serves
the four a client sizes its requests by in `limits` ([capabilities](../api/capabilities.md), `meta-limits`). A request
that says its length (`Content-Length`) is refused before its body is read; a chunked one is cut off at the limit by
the server. A value that is not positive stops startup.

| Variable | Required | Meaning | Default |
|---|---|---|---|
| `UploadLimits__MemoryRequestBytes` | no | A memory push (`POST /v1/memory`), files base64-encoded. Served as `memoryRequestBytes`. | `36001109` (100 files of 256 KiB, base64, and 1 MiB) |
| `UploadLimits__TranscriptChunkBytes` | no | A transcript chunk as sent (`POST /v1/transcripts/.../content`), compressed or not. At most `16777216`: uncompressed, a chunk is at most 16 MiB whatever this says. Served as `transcriptChunkBytes`. | `16777216` (16 MiB) |
| `UploadLimits__SkillRequestBytes` | no | A skill push (`POST /v1/skills`, multipart). Served as `skillRequestBytes`; a client keeps bulk pushes under it too. | `22020096` (20 MiB and 1 MiB of framing) |
| `UploadLimits__SkillBulkRequestBytes` | no | A bulk skill push (`POST /v1/skills/bulk`). Not served. | `104857600` (100 MiB) |
| `UploadLimits__ConfigurationRequestBytes` | no | A configuration, snapshot or diff request (`POST /v1/configurations`, `/v1/snapshots`, `/v1/snapshots/diff`), files base64-encoded. Served as `configurationRequestBytes`. | `15029589` (10 MiB, base64, and 1 MiB) |

The other upload routes keep fixed limits that fit any front door: a memory file write and an agent push (about 400 KiB
and 1 MiB), and the telemetry relay (`TelemetryRelay__MaxRequestBytes`, 1 MiB).

**Profile for AWS Lambda (ADR 0015).** Lambda takes at most 6 MB (6,291,456 bytes) of buffered request, and a binary body
(a transcript chunk, a multipart skill push) arrives base64-encoded in the event, a third larger. 4,000,000 bytes of body
is 5,333,336 once encoded, which leaves room for the headers and the event around it:

```
UploadLimits__MemoryRequestBytes=4000000
UploadLimits__TranscriptChunkBytes=4000000
UploadLimits__SkillRequestBytes=4000000
UploadLimits__SkillBulkRequestBytes=4000000
UploadLimits__ConfigurationRequestBytes=4000000
```

JSON bodies (memory, configurations) are not encoded again, but one number for every route is simpler and still fits.
What it costs: a skill version over about 3.9 MB of files, or a configuration document over about 2.9 MB, cannot be
pushed; a transcript chunk over 4,000,000 bytes compressed is refused until the CLI cuts chunks by `transcriptChunkBytes`
(cli#385). The CLI already batches memory by `memoryRequestBytes`.

### Sign-in

This release has three ways in: GitHub, a passkey ([Passkeys](#passkeys)), and a password the registry makes
([A password](#a-password)). Unless you say otherwise:

| `SignIn__Providers` | `GitHub__ClientId` | What the registry offers |
|---|---|---|
| unset | set | GitHub, and any GitHub account that reaches it may join, as before |
| unset | unset | Its built-in sign-in, by [invite](#invites): a passkey when `PublicOrigin` (or `OpenIddict__Issuer`) is https with a host name, a password otherwise (no address, an IP address, or plain http) |
| set | | What it lists |

A registry that sets only the two GitHub variables needs nothing else. One that sets none of them, on a home server, is described in
[A home server without a GitHub app](#a-home-server-without-a-github-app).

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `GitHub__ClientId` | with `github` | Client id of the GitHub OAuth app for this deployment. Set without its secret, the registry boots, but nobody can sign in, and a warning in its log says so. | `Ov23li...` |
| `GitHub__ClientSecret` | with `github` | That app's client secret. | `...` |
| `SignIn__Providers` | no | The sign-in methods to offer, separated by commas, in the order the sign-in page shows them: `passkey`, `password`, `github`. Unset, see the table above. | `passkey,github` |
| `GitHub__Registration` | no | Who may join with GitHub. `open`: any GitHub account. `invite`: only someone with an [invite](#invites). Unset, it is `open` when `SignIn__Providers` is unset too, and `invite` otherwise. Someone who has an account signs in either way. | `invite` |
| `PublicOrigin` | yes with `passkey` (or `OpenIddict__Issuer`) | The registry's fixed https address. Passkeys belong to its host name. See [Passkeys](#passkeys). | `https://registry.example.com` |

A provider or registration this release does not have stops startup with a message naming the setting, so a registry is
never open to more people than its settings say. So does listing `github` without its client id and secret, and listing `passkey`
without a fixed https host name. One line in the log at startup says what is offered and who may join.

The GitHub OAuth app's **Authorization callback URL** is:

```
https://<public host>/signin-github
```

The path is the GitHub handler's default `CallbackPath` (`GitHubAuthenticationDefaults.CallbackPath` in
`AspNet.Security.OAuth.GitHub`; the registry does not override it, see `SignInRegistration`). The handler builds
the full URL from the request's scheme and host, which are the public ones once forwarded headers apply (below), or
`PublicOrigin` when it is set.
Use a separate OAuth app from the development one, whose callback is `https://localhost:7443/signin-github`.

### Invites

With `GitHub__Registration=invite`, a GitHub sign-in makes an account only with an invite. Without one the person sees a page that
names their GitHub account and says that no account was made, and nothing about them is stored. **Accounts that exist keep working**, and
never need an invite.

An invite is a link, `https://<registry>/join#<code>`, that makes one account, once. Only its hash is stored. The code is
after the `#`, which browsers do not send, so it is not in the proxy's access log. A person whose browser runs no JavaScript pastes the
link on the page.

**The first administrator.** Run this in the registry's container, with the registry's own settings, and open the link it prints:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-invite --admin
```

If people already have accounts, make one of them an administrator instead, by GitHub name or account id:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll make-admin octocat
```

Administrators then make, list and revoke invites at `https://<registry>/invites`. An administrator can do nothing else: not see other
people's data, and not reset their sign-in. No account is an administrator until one of these two makes it one.

| | Made at `/invites` | Made by `create-invite` |
|---|---|---|
| Who can | An administrator, signed in with a browser. No access token can. | Whoever can run a command on the server |
| Good for | 7 days | 24 hours |
| For an administrator | A checkbox | `--admin` |

- **`create-invite [--admin] [--url https://registry.example.com]`** prints only the link to standard output, and everything else to
  standard error, so `link=$(... create-invite)` works. It takes the registry's address from `--url`, else `PublicOrigin`, else
  `OpenIddict__Issuer`. With none of them it prints the code alone, to paste at `/join`. The link is never logged or exported, but it is in whatever
  keeps the command's output: run it from your own terminal, not in a CI job.
- **With `SignIn__Key` set, the command needs the same key.** The registry refuses an invite made without it.
- **`make-admin <account>`** changes nothing when two accounts have the name. It lists them, and takes the id of the right one.
- Both prepare the schema as `Database__Migrate` says first, and exit with code 1 when they did nothing. They do not use the object store.
- **Changing a running registry to `invite`:** an instance that still has the old setting goes on letting anyone join, so the
  change is complete once every old instance has stopped.

### A password

```
SignIn__Providers=password
```

With `password` listed (or chosen by the address, above), someone with an invite joins without a GitHub account and without a passkey:
they choose a name, and the registry makes them a password, 128 random bits shown once beside their eight recovery codes. Nobody chooses
one. It is meant for a password manager: the page that shows it is a sign-in form, and pressing its button signs in and lets the browser's
or the password manager's "save password" prompt keep it. They sign in from then on with that password alone, on the sign-in page's
form, which has no user name. **Joining with a password always needs an invite.**

- **Nothing can be guessed, so nothing is limited.** There is no lockout and no failure count, and a wrong password says only that it is
  not one of this registry's. There is no user name, so nobody can find out who has an account.
- **Only its SHA-256 is stored,** and the registry finds the account by it. It is in no log, trace or address the registry makes. With
  `SignIn__Key` set, the password carries a tag, so a made-up one is refused without the database ([Sign-in key](#sign-in-key)).
- **The pages need no JavaScript.** It is a plain form; the copy buttons are the only script.
- **Lost?** A recovery code, or a link from you, signs in to `/account`, which makes a new password and shows it once. The old one
  stops working at that moment. A signed-in person can make a new one there too, within ten minutes of signing in.
- `password` works at any https address, an IP address included, which is what it is for. On a registry that does not offer
  it, `/login/password`, `/join/password` and `/account/password` answer `404`.
- **Deploying it over the release before:** its instances serve the migrated database, but do not know the `/login/password` form, so
  a sign-in that reaches one answers `404` until the deploy replaces it.

#### A home server without a GitHub app

A registry on your own network, reached by an IP address such as `https://192.168.1.50`, cannot have passkeys (browsers allow them only on
https host names) and need not have a GitHub app. Leave `SignIn__Providers`, `GitHub__ClientId` and `GitHub__ClientSecret` unset, and
it offers a password by invite:

```
# no SignIn__Providers, no GitHub__ClientId, no GitHub__ClientSecret
PublicOrigin=https://192.168.1.50
```

It still needs https: a production registry refuses the CLI's and claude.ai's sign-in over plain http, and its sign-in cookies are
https-only. Put it behind a reverse proxy with a certificate your machines trust, such as one from your own certificate authority
or Caddy's `tls internal` ([Behind the reverse proxy](#behind-the-reverse-proxy)).

1. Start the registry. Its log says `Sign-in offers password. Registration is invite`.
2. Make the first administrator's invite in the container, and open the link it prints (with no `PublicOrigin`, it prints the code to
   paste at `/join`):

   ```bash
   docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-invite --admin
   ```

3. Choose "a password", then a name. Save the password and the recovery codes in your password manager, and press the button.
4. Invite everyone else from `/invites`.

If you later give the registry an https host name, add `SignIn__Providers=passkey,password` to keep the passwords working while people
add passkeys at `/account`; without the setting, the new address chooses passkeys alone and the passwords stop being offered.

**As built (registry#298).** The address decides only when neither `SignIn__Providers` nor `GitHub__ClientId` is set: a host name over
https, or `localhost`, gives passkeys, anything else (an IP address, or no address) a password, and the way not chosen answers `404`. A password is 26 characters
(34 with `SignIn__Key`, whose last 8 characters are its tag), shown in groups of four; case, spaces and dashes do not matter when it is typed.
One account has one password; a new one replaces it. A registry in `Development` with neither setting stays as before (GitHub and the dev sign-in, open);
list `password` to try it locally. The setup link in the log that ADR 0017 section 3 describes is not built yet:
`create-invite --admin` makes the first administrator, as above.

### Passkeys

```
SignIn__Providers=passkey,github
GitHub__Registration=invite
PublicOrigin=https://registry.example.com
```

With `passkey` listed, someone with an invite can join without a GitHub account: they choose a name, and their phone, computer or
password manager makes a passkey for the registry. They sign in with it from then on, from the sign-in page's "Continue with a passkey".
**Joining with a passkey always needs an invite**, whatever `GitHub__Registration` says. With `passkey` alone, the registry offers no
GitHub sign-in and needs no GitHub app.

- **The host name is fixed.** A passkey belongs to the registry's host name (its RP ID), which the registry takes from `PublicOrigin`,
  else `OpenIddict__Issuer`, never from a request. It must be a name, not an IP address, and https (`http://localhost` works for
  development). Without one, startup stops with a message naming the setting.
- **Changing the host name later disables every passkey.** Browsers offer a passkey only on the host it was made for, so after a move
  every passkey account needs a recovery code or a recovery link ([Getting back in](#getting-back-in)) to make a new passkey. Choose
  the name before the first person joins, and keep it.
- **A name** is 1 to 39 letters A to Z and digits, with a single dash, dot or underscore between them. It is unique whatever its
  case, among passkey accounts and the GitHub names the registry has seen. It cannot be changed. `make-admin` takes it, as it takes a
  GitHub name.
- **The pages need JavaScript** for the passkey prompt. Without it they say so, and offer GitHub when it is listed.
- **With `SignIn__Key` set**, starting a passkey sign-in or join, and refusing an answer that names no account the key made, touch no
  database ([Sign-in key](#sign-in-key)).
- **Deploying it over the release before** (0.19.0): its instances serve the migrated database, but cannot read a passkey sign-in's
  cookie, and answer such a browser's sign-in with an error until the deploy replaces them. They make no account from it.

### Getting back in

A registry that offers passkeys or a password gives each person ways back in, and needs no email for any of them. With passkeys:

| Lost | Way back |
|---|---|
| One device | Another passkey. Each person adds, names and removes up to 20 at `https://<registry>/account` |
| Every device | A recovery code. Eight are shown once, when the account is made; each signs in once, to `/account`, which asks for a new passkey |
| The codes too | A recovery link from you: `create-recovery-link <account>`, below |

- **`/account`** lists the account's passkeys with their names and when each was last used, and makes a new set of recovery codes,
  shown once, which replaces the old set. A change needs a sign-in less than ten minutes old; after that the page asks the person to
  sign in again. The last way in to an account cannot be removed. After a recovery code, "Remove every other passkey" removes all but
  the new one, for a device that was lost or stolen.
- **With a password** instead, a recovery code or link signs in to `/account`, which makes a new password; the one that was lost
  stops working then. Codes and links work as below.
- **A recovery code or link does not remove the old passkeys.** The person may only have forgotten a device.
- **An account that signs in only with GitHub** gets back in through GitHub's own account recovery, or a link from you.
- Codes and links are stored only as hashes, and are in no log, trace or address the registry makes. A link is
  `https://<registry>/recover#<code>`: the code is after the `#`, which browsers do not send.

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-recovery-link octocat
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-recovery-link octocat --sign-out-everywhere
```

- **`create-recovery-link <account> [--sign-out-everywhere] [--url https://registry.example.com]`** takes a name or an account id, as
  `make-admin` does, and prints only the link to standard output, as `create-invite` does: run it from your own terminal and give the link
  to that person only. The link signs in once, within 24 hours. A new link replaces the account's earlier one. With `SignIn__Key` set, the
  command needs the same key.
- **`--sign-out-everywhere`** is for a stolen device. It also signs every browser of the account out, revokes every CLI and MCP sign-in
  (their refresh tokens and access tokens are refused from their next request) and revokes every access token (`protostar_pat_`). People
  who use the account make new access tokens afterwards.
- **During a deploy,** an instance of the release before does not know that the account was signed out, and goes on taking its old
  sign-ins until it is replaced. Run the command once the deploy has finished, or again after it, and give out the newest link.
- **Cost:** on a registry that offers passkeys, each API request made with a CLI's sign-in looks up that sign-in, one query, so that one
  this command ended is refused at once. `/mcp` already did. Registries without passkeys look nothing more up.
- A registry that offers neither passkeys nor a password answers `/account` and `/recover` with `404`, and the command refuses with exit
  code 1.

### Sign-in key

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `SignIn__Key` | no; set it when the database sleeps while nobody uses it (AWS Lambda with Aurora) | 32 random bytes in base64. The registry then recognises its own cookies, access tokens and invites without the database, and opens no database connection for a request without one of them. `/health` then needs a token. | `openssl rand -base64 32` |
| `SignIn__PreviousKey` | no, only after replacing the key | The key before it. Access tokens and invites made with it still work; browser sign-ins do not. | the old value |

Set but empty, not base64, not exactly 32 bytes, `PreviousKey` without `Key`, or the same key in both stops startup with a
message naming the setting. Read [The sign-in key](#the-sign-in-key) before you set it on a registry that already has users.

### Token signing and encryption keys

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `OpenIddict__SigningCertificate__Path` | yes | PFX file with the key that signs access and identity tokens, mounted read-only. | `/token-certs/signing.pfx` |
| `OpenIddict__SigningCertificate__Password` | yes (unless the PFX has none) | Its password. | from `passwords.env` |
| `OpenIddict__EncryptionCertificate__Path` | yes | PFX file with the key that encrypts authorization codes and refresh tokens. | `/token-certs/encryption.pfx` |
| `OpenIddict__EncryptionCertificate__Password` | yes (unless the PFX has none) | Its password. | from `passwords.env` |
| `OpenIddict__SigningCertificate__Base64`, `OpenIddict__EncryptionCertificate__Base64` | instead of `__Path`, on hosts with no volume | The PFX file's bytes in base64, for a host that passes secrets as environment variables (AWS Lambda, where the deployment's image fetches them from Secrets Manager, ADR 0015). Set `__Path` or `__Base64` for each certificate, not both; the two certificates may use different ones. | `base64 -w0 signing.pfx` |
| `OpenIddict__Issuer` | no, recommended | Pins the OIDC issuer instead of deriving it from each request. Set it to the public origin. | `https://registry.example.com` |

Without both certificates a non-Development registry exits at startup with a message naming these
variables. A missing file, a value that is not base64, a wrong password, a certificate without its private key, or a
certificate given both as a file and as base64 also stops it, naming the setting. A base64 value is never written to
a message or a log. It never falls back to development keys.

### Reverse proxy

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `ForwardedHeaders__KnownProxies` | yes behind a proxy (this or the next) | Comma-separated IP addresses of the proxy, as the API sees the connection. | `192.0.2.10` |
| `ForwardedHeaders__KnownNetworks` | alternative to the above | Comma-separated CIDR ranges whose members are trusted as proxies. Prefer exact addresses. | `192.0.2.0/28` |

| `PublicOrigin` | no; yes when the proxy connects from loopback and passes client headers through (the Lambda Web Adapter) | The origin the registry names itself by: scheme, host and optional port, nothing else. Every request carries it before anything else runs, and `X-Forwarded-Proto` and `X-Forwarded-Host` are no longer read. | `https://registry.example.com` |

An entry that is not an address or range stops startup. Loopback is always trusted. A `PublicOrigin` with a path,
query, fragment, user name or a scheme other than `http` or `https` stops startup too.

### Origin secret

| Variable | Required | Meaning | Example |
|---|---|---|---|
| `OriginSecret__Current` | no; yes when the registry's own address is public behind a front door (a Lambda function URL) | The value the front door sends in the `Protostar-Origin-Secret` header. Set, every request without it is refused. | `openssl rand -hex 32` |
| `OriginSecret__Previous` | no, only while rotating | A second value that is accepted too. | the old value |

Set but empty, with a space, line break or non-ASCII character in it, or `Previous` without `Current`, stops startup.
See [Only through the front door](#only-through-the-front-door).

### Optional

| Variable | Meaning | Example |
|---|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` and the other `OTEL_*` variables | Send traces, logs and metrics to an OpenTelemetry collector. Unset means nothing is sent. See [Telemetry](#telemetry). | `http://otel-collector:4318` |
| `Logging__LogLevel__Default` | Log level. EF Core logs every SQL command at `Information`; `Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Warning` quiets it. `System.Net.Http.HttpClient` and `Polly` ship at `Warning`, so the telemetry exporter's own requests do not log every export; `Logging__LogLevel__System.Net.Http.HttpClient=Information` brings them back. | `Information` |

## Signing and encryption keys

**Choice: PFX files mounted into the container, passwords from the environment.** Not base64 PFX in an
environment variable, because:

- The keys must outlive the container (tokens are kept by every CLI across registry restarts and upgrades), and
  a file on the host, backed up with the deployment, makes that the obvious state of affairs.
- Environment variables are visible to anyone who can `docker inspect` the container and tend to end up in
  logs and shell history. A 3 KB base64 blob is also awkward in a `.env` file. The password alone in the
  environment is low value without the file.
- A read-only bind mount works the same with Docker secrets or any secret manager that writes files.

The exception is a host with no volume at all. On AWS Lambda (ADR 0015) the certificates are kept in Secrets
Manager. The registry does not read it: the image the deployment derives from this one fetches them before it starts the
registry and passes them to the process as the environment variables `OpenIddict__*__Base64`. They are never set as the
function's own environment variables (the 4 KB limit on all of those cannot hold two of them anyway).

Generate them once per deployment:

```bash
sudo scripts/generate-token-certificates.sh --owner 1654 ./token-certs   # the container's user must read them
```

`--owner 1654` gives the `.pfx` files to the container's user and keeps them mode 600; `passwords.env` goes back
to the user who ran `sudo`. Without root, `--mode 644` makes them readable by every user instead, which is safe
because each is encrypted with its password. With neither option the files are mode 600 and yours, and the
script says how to make them readable.

It writes `signing.pfx` (key usage `digitalSignature`) and `encryption.pfx` (`keyEncipherment`), self-signed RSA
3072, valid ten years, and `passwords.env` with the two random passwords as the `OpenIddict__*__Password`
variables. It refuses to overwrite existing files. Self-signed is correct: OpenIddict uses only the key pair and
publishes the public signing key at `/.well-known/jwks`; nobody validates a chain.

**Back up `token-certs/` and the passwords.** Losing or replacing either key signs every user out: access
tokens stop validating and refresh tokens cannot be decrypted, so each CLI has to `protostar auth login` again.
Rotation without that (OpenIddict accepts several certificates and signs with the newest) is not built yet.
OpenIddict refuses an expired certificate, so plan to replace them before the ten years are up.

## Behind the reverse proxy

The API serves plain HTTP and OpenIddict refuses any request it believes is plain HTTP, so it must see the
request as the proxy received it:

1. The proxy terminates TLS for `<public host>` and forwards to `http://<docker host>:<published port>`.
2. It sends `X-Forwarded-Proto: https` and `X-Forwarded-For`, and either passes the original `Host` header or
   sends `X-Forwarded-Host`. Nginx Proxy Manager does this by default for a proxy host with scheme `http`.
3. `ForwardedHeaders__KnownProxies` holds the proxy's address as the API sees it. With a published port and the
   proxy on another machine, that is the proxy machine's IP (Docker's port forwarding keeps the source address).
   Headers from any other peer are ignored, so nobody can claim a different scheme or host by sending them.

Then the discovery document, the issuer, the GitHub callback and all redirects use `https://<public host>`.
Setting `OpenIddict__Issuer` as well pins the issuer even for a request that reaches the API another way.

### One configured public origin

Forwarded headers are believed from loopback as well as from the known proxies. That is safe when nothing but the
proxy can reach the API from loopback and the proxy sets the headers itself. It is not when the thing on loopback
relays what the client sent, as the Lambda Web Adapter does behind CloudFront: a client could then send
`X-Forwarded-Host: attacker.example` and the registry would name that host in its issuer, its GitHub callback and its
MCP metadata. Set `PublicOrigin` to the public origin in that case, and wherever the origin is known in advance:

```
PublicOrigin=https://registry.example.com
```

With it set, the registry puts that scheme and host on every request first, reads only `X-Forwarded-For` (for the
client address), and pins the issuer to `https://registry.example.com/` (unless `OpenIddict__Issuer` pins it to
something else). The GitHub callback, the OpenID configuration and its endpoints, the MCP resource identifier and its
protected resource metadata, the MCP origin check and the OpenAPI security scheme then all use it, whatever a request
claims. The GitHub OAuth app's callback is `<PublicOrigin>/signin-github`.

Unset, nothing changes: the origin comes from each request as above, and a Development stack on
`https://localhost:7443` needs no setting.

### Only through the front door

When the registry's own address can be reached from outside, anyone who learns it can go around the proxy. Where the
network cannot prevent that, as with a Lambda function URL behind CloudFront, give both sides a secret: the proxy adds the
header `Protostar-Origin-Secret` to every request, replacing any the client sent, and the registry gets the same value:

```
OriginSecret__Current=<openssl rand -hex 32>
```

A request whose header is missing, wrong or sent more than once then gets a `403` with no body, before its body is read and
before sign-in, rate limits or any database connection. The exception is exactly `/alive`, for a readiness check that does
not pass the proxy; `/alive/`, `/ALIVE` and `/health` are refused like everything else. That includes the image's
`HEALTHCHECK`, which probes `/health` without the header: where Docker runs the image, override it or leave this unset.
The value is never logged, traced or returned; a refusal shows on the request's span as `protostar.refusal=origin-secret`.

To rotate it without refusing anyone:

1. Set `OriginSecret__Previous` to the old value and `OriginSecret__Current` to the new one, and restart every instance.
2. Change the header value at the proxy, and wait until that has reached all of it.
3. Remove `OriginSecret__Previous` and restart again. Remove it, do not empty it: an empty value stops startup.

Unset, which is the default, nothing is checked.

### The sign-in key

A registry normally looks everything up: its Data Protection keys for a browser's cookie, and an access token by its hash. So
a stranger with a made-up cookie or token makes it open a database connection. That costs nothing where the database is always on,
so **most registries should leave this unset**. It matters where the database sleeps while nobody uses it.

```bash
openssl rand -base64 32      # SignIn__Key, from a secret store, the same on every instance
```

With the key set:

- Browser sign-ins, GitHub sign-ins in progress and the consent form are sealed with a key made from it. The `DataProtectionKeys`
  table is neither read nor written.
- Every access token the registry makes ends in a tag made with it. The token is longer (89 characters, still
  `protostar_pat_` and letters and digits), and every CLI release that has access tokens accepts it. One without a valid tag is answered `401` without a lookup.
- The code of every invite ends in such a tag too (42 characters instead of 26), and one without it is refused without a lookup. So
  [`create-invite`](#invites) needs the key as well. So does every recovery code and link (28 characters instead of 20), and
  [`create-recovery-link`](#getting-back-in).
- The authorization code a client gets after its browser signs in ends in a tag too, which the registry takes off before it looks the
  code up. A made-up code or refresh token sent to `/connect/token` is answered `invalid_grant` without a lookup.
- **No proof, no database.** A request opens a database connection only once something it carries has shown that the registry made it:
  a browser sign-in that opened, an access token, invite, recovery code or passkey answer whose tag proves, a client's token whose
  signature is valid, a code with its tag, a refresh token that decrypts, or GitHub's answer to a sign-in the registry began. The guard
  stands where a connection opens, not in front of a list of routes, so a route that queries without asking for any of these is answered
  `401` with the problem `proof-required`, and the registry logs a warning naming the route. Operator commands and background work are not
  requests and are not asked.
- **A browser that is not signed in** goes from `/connect/authorize` to the sign-in page (or straight to the only provider) before the
  client is looked up. So a client that is not registered, or a redirect address it may not use, is refused after the sign-in, not before.
- **`/health` needs a token**, read-only or not, in `Authorization: Bearer`, because its checks open a connection. Without one it answers
  `401`. `/alive` stays open. The image's `HEALTHCHECK` probes `/health` without a token, so where Docker runs the image with the key,
  override the health check to probe `/alive`.
- What a request opens, with and without the key, is the table in `StartupOnFirstUse.feature`; a scenario there asks every mapped
  endpoint with nothing, a made-up cookie and made-up tokens, and fails if any opens a connection.
- The key is never logged, traced or returned, and it is not kept in the database. **Back it up** with the token certificates.

**Set it before the first account.** On a registry that already has users:

| Made before the key | After you set it |
|---|---|
| Browser sign-ins | People sign in again, once |
| CLI and MCP sign-ins made in a browser | Keep working |
| Invites nobody has used yet | Refused. Make them again |
| Recovery codes and links | Refused. People make a new set at `/account`; you make new links |
| A code a client got moments before, not yet exchanged | Refused. The client signs in again |
| **Access tokens (`protostar_pat_...`), in containers, CI and configuration files** | **All refused with `401`, until each is made again** |

An old token has no tag, so the registry cannot tell it from a made-up one without looking it up, and that lookup is what the key exists
to avoid. There is no setting to let old tokens in. The refusal tells the caller to make a new token, and the registry logs
a warning at every start while the key is set. To move over, set the key on every instance at the same time, then for each token revoke it
and make a new one with the same name (it keeps its machine), and put the new value where the old one was. Removing the key again
makes the old tokens work, and the new ones go on working too.

**If the key leaks, replace it at once.** Whoever has it can make a browser sign-in for any user.

1. Set `SignIn__PreviousKey` to the old key and `SignIn__Key` to a new one, and restart every instance together. The old key's browser
   sign-ins stop working immediately, for you and for whoever has it, and people sign in again. Access tokens keep working: the old key
   can still make a tag, but a tag only leads to a lookup, which a made-up token fails.
2. What was obtained with a forged sign-in outlives the key. Have people look for access tokens and connected clients
   they do not know and revoke them. To end every CLI and MCP sign-in as well, replace the
   [token certificates](#signing-and-encryption-keys).
3. Remove `SignIn__PreviousKey` when the access tokens from before have been replaced or have expired (at most 365 days). Only one
   previous key is accepted, so replacing the key again refuses the tokens of the key before last. Remove it, do not empty it.

Without `SignIn__PreviousKey`, replacing the key refuses every access token made with the old one. The same steps serve for a
key that did not leak.

### Sign-in through the proxy

The CLI's sign-in keeps working through the proxy: the `protostar-cli` client is a public client with loopback
redirect URIs (`http://127.0.0.1/callback`, `http://localhost/callback`, any port, RFC 8252). The browser is
redirected to `127.0.0.1` on the user's own machine, which the proxy never sees. The proxy must not rewrite
`Location` headers (Nginx Proxy Manager does not).

**Symptoms of a missing or wrong known proxy:** `/.well-known/openid-configuration` answers `400` with
`This server only accepts HTTPS requests` (ID2083), or shows `http://` URLs.

## Migrations

**The registry applies pending EF Core migrations at startup**, in every environment, before it starts serving
or runs its background services, so the client seeder, the orphan sweep and reprocessing always see the current schema. There
is no separate migration step to forget, and an image upgrade migrates itself.

It is safe with one instance, which is how the registry runs: nothing else writes the schema. It is also safe if
two instances ever start together: EF Core takes `LOCK TABLE "__EFMigrationsHistory" IN ACCESS EXCLUSIVE MODE`
for the duration, so the second waits and then finds nothing to apply. A migration that fails stops startup with
the error, and the container restarts and retries.

On an empty database the first start logs one `fail` for `relation "__EFMigrationsHistory" does not exist`: that
is EF Core checking for the table before creating it, not an error.

Before it migrates, the registry compares the database's applied migrations with its own. A database that is behind
is the normal upgrade. A database with a migration this build does not know was migrated by a newer release: the
registry logs one `crit` line naming those migrations, changes nothing, and exits with code 1. That stops an older
image rolled back over a newer schema from running on tables it does not understand; run the newer release again,
or restore the database backup taken before upgrading to it.

Back up the database before upgrading to a release whose notes mention a migration; migrations only go forward. On a
home server, `./registry.sh update` backs up first ([Upgrade, back up and restore](../self-hosting/maintain.md)).

### Choosing when it migrates

Migrating on start suits one container and a database it owns. When you run migrations as their own step (a
Kubernetes Job, a pipeline, or a DBA who reviews schema changes first), set `Database__Migrate`:

| Value | At startup |
|---|---|
| `apply` (default) | Applies pending migrations, then serves. |
| `validate` | Serves only when no migration is pending. Otherwise it logs one `crit` line naming the pending migrations and exits with code 1, changing nothing. |
| `off` | Does not look at the schema. For a deployment that manages it entirely elsewhere; the newer-schema refusal does not run either. |

The registry checks this, and that the [object store](#object-store-see-adr-0001-and-adr-0013) is its own, before it serves. Leave that
as it is on a server. `Startup__Checks=first-use` (default `start`) makes it wait for the first request that needs the database, for a
[deployment on AWS Lambda](./aws-lambda.md#startup-checks), where every cold start would otherwise wake a paused database; a
refused registry then stays up and answers `503`.

The operator commands `compact-sessions`, `reparse-sessions`, `adopt-object-store`, `create-invite`, `make-admin` and `create-recovery-link`
do the same before anything else (the last three look only at the schema), and exit with code 1 where the registry would refuse to start. `sweep-orphan-blobs` never migrates: with `apply` it
checks as `validate` does, and refuses a database that is empty, behind or newer with one `crit` line and exit code 1,
having listed, deleted and changed nothing. With `off` no command looks at the schema, so `sweep-orphan-blobs` and
`compact-sessions`, which delete blobs, must then come from the release the schema belongs to.

A registry that is still serving when a newer release migrates its database, as in a rolling deploy, stops its orphan sweep
and its compaction: each checks the applied migrations again before it deletes, logs one warning, and deletes nothing more.
`sweep-orphan-blobs` and `compact-sessions` do the same part way through, and exit with code 1. With `off` nothing checks, so
stop the old instances before migrating.

`apply` and `validate` both refuse a database a newer release migrated, as above. The image runs the migration on its
own, with no .NET SDK needed, given the same settings as the registry (at least `ConnectionStrings__registrydb`):

```bash
docker run --rm --env-file registry.env ghcr.io/voidprojectssoftware/protostar-registry:<tag> migrate
docker run --rm --env-file registry.env ghcr.io/voidprojectssoftware/protostar-registry:<tag> migrate --script > upgrade.sql
```

`migrate` applies the pending migrations and exits 0 (also when there are none). `migrate --script` writes the SQL that
would bring the database up to date to standard output, from the last migration it has, and changes nothing; the
script is idempotent (each migration checks the history table first), so it is safe to run with `psql -f` after
review. Log lines go to standard error. Both exit 1 on a database a newer release migrated.

Every shipped migration stays as it was, so any release upgrades straight to the latest: there are no required
intermediate versions.

### Kubernetes: migrate in a pre-upgrade Job

With Helm, run `migrate` as a hook before the new pods start, and set `validate` on the registry itself so a pod
never starts on a schema the Job did not finish:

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
                name: protostar-registry   # holds ConnectionStrings__registrydb
```

and on the registry's Deployment:

```yaml
          env:
            - name: Database__Migrate
              value: validate
```

The hook Job runs the image's entry point with `migrate`, so it applies the migrations and exits; Helm waits for it to
succeed before upgrading the Deployment. Back up the database before the upgrade, as anywhere else.

## Telemetry

The registry speaks OpenTelemetry. Give it a collector's address and it sends **traces** (one per request:
the HTTP server span, a span for each service method, the database and object store calls, and MCP tool
calls), **logs** (every record carries the trace and span id it was written in) and **metrics** (ASP.NET Core,
HttpClient and .NET runtime). A [CLI](https://github.com/voidprojectssoftware/protostar-cli) that sends
telemetry too passes its trace along, so a command and the registry's work for it are one trace. The design is
[ADR 0011](../architecture/decisions/0011-telemetry-one-trace-per-action.md).

### What is sent, and what never is

Names, ids, versions, counts, sizes, durations and outcomes: a skill's name, a memory file's relative path,
project, machine and user ids, `protostar.outcome=refused` and why, the parameterized SQL of a query, an
object store key (made of ids only), an exception's type and stack trace.

Never: file contents, session transcripts, memory text, skill or agent bodies, search text (every query-string
value on an HTTP span reads `Redacted`), configuration values, tokens or secrets of any kind, authorization
headers, git remote URLs, absolute local paths, SQL parameter values, and the messages of exceptions thrown by
libraries (they can quote the input they failed on). The acceptance suite checks this on every build: it puts a
fresh canary into a skill, a memory file, a transcript, a search and a remote URL's password, and fails if the
canary or the user's token appears anywhere in what the registry exported (`Telemetry.feature`).

The backend still learns what the registry's database knows about who did what: user and project ids, skill
names, memory paths. Treat it with the same care as the database.

### The variables

These are the standard OpenTelemetry variables; the registry reads them from its environment like any other
setting.

| Variable | Default | Meaning | Example |
|---|---|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | unset: nothing is sent | The collector's OTLP base URL. With `http/protobuf` the registry appends `/v1/traces`, `/v1/logs` and `/v1/metrics`. | `http://otel-collector:4318` |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` (the .NET default) | `http/protobuf` for port 4318, `grpc` for port 4317. Set it: most guides and collectors assume 4318 and HTTP. | `http/protobuf` |
| `OTEL_EXPORTER_OTLP_HEADERS` | none | Headers for a collector that wants credentials, `key=value` pairs separated by commas. | `Authorization=Bearer abc123` |
| `OTEL_RESOURCE_ATTRIBUTES` | none | Attributes on everything sent, to tell deployments apart. Set `deployment.environment.name`. | `deployment.environment.name=production` |
| `OTEL_SERVICE_NAME` | `protostar-registry` | The `service.name` everything is sent under. | `protostar-registry` |
| `OTEL_TRACES_SAMPLER` | `parentbased_always_on` | Which traces to keep (below). | `parentbased_traceidratio` |
| `OTEL_TRACES_SAMPLER_ARG` | none | The ratio for the `traceidratio` samplers, 0 to 1. | `0.25` |
| `OTEL_TRACES_EXPORTER` | `otlp` | `none` sends no traces. | `otlp` |
| `OTEL_LOGS_EXPORTER` | `otlp` | `none` sends no logs over OTLP (the console still writes them). | `none` |
| `OTEL_METRICS_EXPORTER` | `otlp` | `none` sends no metrics. | `none` |
| `OTEL_SDK_DISABLED` | `false` | `true` turns telemetry off completely: no spans are even made. | `true` |

The `OTEL_*_EXPORTER` variables are read by the registry itself (the .NET SDK does not support them) and know
the values `otlp` and `none`. The other standard `OTEL_BSP_*`, `OTEL_BLRP_*` and `OTEL_EXPORTER_OTLP_TIMEOUT`
variables work as the specification says; the defaults are fine.

**Sampling.** The default keeps every trace the registry starts, and follows the caller's decision when the
request carries a `traceparent` (a CLI with telemetry on): if the CLI kept its trace, the registry's spans join
it. A personal or family registry sends a few spans per request and should keep the default. A busy one can
keep a share with `OTEL_TRACES_SAMPLER=parentbased_traceidratio` and `OTEL_TRACES_SAMPLER_ARG=0.25`; logs and
metrics are not sampled.

**A collector that is down or unreachable never fails a request.** Telemetry is sent in the background in
batches every few seconds; a batch the collector does not take is dropped.

**A host that freezes between requests** (AWS Lambda, ADR 0015) never gets to send those batches: what a request
recorded waits for the next thaw and is lost when the instance is recycled. There, set
`Telemetry__FlushEachRequest=true` and run a collector or a small forwarder next to the registry, at a
loopback `OTEL_EXPORTER_OTLP_ENDPOINT`. Each request's spans, log records and metrics are then flushed to it once
the response has completed, so a streamed response is never held back. The flush waits at most `Telemetry__FlushTimeout`
(default `00:00:05`) for the traces and again for the logs; the metrics take up to `OTEL_EXPORTER_OTLP_TIMEOUT` (10 seconds)
when the endpoint accepts and does not answer. The registry refuses to start with the setting on and an endpoint
that is not on loopback: a flush per request is a local round trip, never one across the internet. Leave it off
everywhere else.

### Operator commands

With `OTEL_EXPORTER_OTLP_ENDPOINT` set, every operator command (`migrate`, `compact-sessions`, `sweep-orphan-blobs`,
`reparse-sessions`, `adopt-object-store`, `create-invite`, `make-admin`, `create-recovery-link`) exports before its process ends. Without it, nothing is different.

- **What arrives:** one trace, whose root span is `Command.<command>` with `process.exit.code` and `protostar.outcome`; the
  command's log lines, in that trace; and one set of metrics. The root span's status is Error when the exit code is not 0,
  so one search finds the runs that failed or were refused. A command that crashes also logs `The <command> command failed.`
- **The exit code is the command's own,** whatever the endpoint does.
- **The time it can cost:** all three signals are flushed together, for at most `Telemetry__CommandFlushTimeout` (default
  `00:00:03`) in all. An endpoint that answers costs about 0.15 seconds, one that refuses connections about 0.25, and one that
  never answers the whole 3 seconds. An export the endpoint does not take is dropped, not retried.
- **SIGTERM** (`docker stop`, ECS stopping a task): what the command recorded so far is exported within the same limit, its
  root span with status Error and the description `SIGTERM`, and then the process ends as it would have, with 143. Spans still
  open at that moment are not exported. SIGKILL exports nothing.
- **Never exported:** the invite `create-invite` makes, the link `create-recovery-link` makes, and the account given to either of
  `make-admin` and `create-recovery-link`.
- **Not exported:** a setting that stops the registry before it is built, such as a missing token certificate. Only the
  console has it.

### Logs: pick one path

Logs can reach a backend two ways: the console (`docker logs`, one JSON line per record outside Development,
with `TraceId` and `SpanId`), which an agent such as Grafana Alloy or Promtail ships to Loki, and OTLP. If an
agent already ships the container's logs, set `OTEL_LOGS_EXPORTER=none`, so each line arrives once and the
console line is the one to search (its `TraceId` finds the trace). Otherwise leave OTLP logs on and the
backend gets them already linked to their traces.

### Examples

A collector that takes all three signals (the OpenTelemetry Collector, Grafana Alloy, an OTLP-capable vendor):

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production
```

Traces straight to Grafana Tempo's OTLP receiver, which takes traces only, with logs already shipped from the
console:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://tempo.example.lan:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production
OTEL_LOGS_EXPORTER=none
OTEL_METRICS_EXPORTER=none
```

To add them to a running registry, see
[Send telemetry to a collector](../self-hosting/maintain.md#send-telemetry-to-a-collector).

### The OTLP relay for CLIs

With an OTLP endpoint whose protocol is `http/protobuf` or `http/json`, the registry also relays telemetry: a
signed-in CLI (any user of this registry, read-only access tokens included) may send its own traces and logs to
`POST /v1/telemetry/v1/traces` and `/v1/telemetry/v1/logs`, and the registry forwards them to the same endpoint,
with `OTEL_EXPORTER_OTLP_HEADERS`. So a laptop or container needs no route to your collector, and the collector is
never exposed. `/v1/meta` lists `otlp-relay` while it is on; with no endpoint, or with `grpc` (the default when the
protocol is unset), it is off and the routes answer `404`. A signal you do not export yourself
(`OTEL_TRACES_EXPORTER=none` or `OTEL_LOGS_EXPORTER=none`) is not relayed either.

What a CLI sends arrives with `protostar.owner.id` (the sender's user id) and `protostar.machine.id` stamped on it
by the registry, so you can tell users and machines apart and no client can claim to be another. It carries what
those users' CLIs record, under the same rules as the registry's own: names, ids, counts and durations, never
content. On a registry shared with other people, their telemetry reaches your backend too.

| Setting | Default | Meaning |
|---|---|---|
| `TelemetryRelay__Enabled` | `true` | `false` turns the relay off while the registry still exports its own telemetry. |
| `TelemetryRelay__Mode` | `queue` | `queue` answers a request once its export is queued, and a background forwarder sends it. `inline` forwards within the request and answers after it (at most `ForwardTimeout` later), for a host that freezes between requests, such as AWS Lambda (ADR 0015). Inline answers with the same statuses: `202` whether the export was forwarded or dropped, and never `503`, since nothing is queued. |
| `TelemetryRelay__MaxRequestBytes` | `1048576` | The largest request, as sent and uncompressed; larger is `413`. |
| `TelemetryRelay__RequestsPerMinute` | `600` | Requests a minute from one access token or signed-in user; more is `429` with `Retry-After`. |
| `TelemetryRelay__QueueCapacity` | `64` | Exports waiting to be forwarded (queue mode). While it is full, more are answered `503` and dropped, never held. |
| `TelemetryRelay__ForwardTimeout` | `00:00:10` | How long one forward may take before it is dropped. |

The per-caller rate is counted in memory, so it is per instance. With several instances behind a load balancer a
caller gets that many requests a minute from each, and on AWS Lambda, where each instance serves one request at a time,
it does not bound a caller at all: the function's reserved concurrency is the real cap.

Drops are counted on the metric `protostar.telemetry_relay.dropped` (by `protostar.telemetry.signal` and
`protostar.telemetry.drop_reason`), and a forward the collector refuses or does not answer logs a Warning.

## Data that must persist

| What | Where | If lost |
|---|---|---|
| Postgres data | volume at `/var/lib/postgresql` (Postgres 18 keeps it in `18/docker` below that) | everything |
| Object store data | RustFS volume at `/data`, or the `ObjectStore__Root` volume with the filesystem provider | all transcript content |
| Token keys | `token-certs/` on the host, mounted read-only | every user signed out |
| The sign-in key, if you set one | your secret store or `.env` | browsers signed out, every access token refused |

Data Protection keys (which protect browser sign-in sessions, in-flight GitHub sign-ins and the consent form) are kept in
Postgres, in the `DataProtectionKeys` table, each encrypted with the token encryption certificate. They need no volume
of their own: they are backed up with the database, and every instance of the registry shares them, so a browser stays
signed in across restarts and whichever instance answers. A volume at `/home/app/.aspnet/DataProtection-Keys` from
older instructions is no longer used and can be removed. Upgrading from a release that kept them there signs browsers
out once (not CLI tokens). Losing the table does the same; losing the encryption certificate makes the stored keys
unreadable, with the same effect. With a [sign-in key](#the-sign-in-key) the table is not used.

## Health

`/health` answers `Healthy` (200) when the app and its Postgres connection are up, `Unhealthy` (503)
otherwise; `/alive` checks only the process. Both return just the status word. With an
[origin secret](#only-through-the-front-door) set, `/health` needs the header and `/alive` does not. With a
[sign-in key](#the-sign-in-key) set, `/health` also needs an access token (`Authorization: Bearer protostar_pat_...`, read-only
will do) and answers `401` without one. The image's `HEALTHCHECK` probes `/health` every 30 seconds.

## Checking a deployment

```bash
curl -s https://<public host>/v1/meta                              # version, API majors and capabilities
curl -s https://<public host>/health                               # Healthy (with SignIn__Key: add -H "Authorization: Bearer <access token>")
curl -s https://<public host>/.well-known/openid-configuration     # issuer and endpoints are https://<public host>/...
protostar auth login --registry https://<public host>              # GitHub sign-in end to end
```

`capabilities` in that answer names the features this build serves (see
[docs/api/capabilities.md](../api/capabilities.md)). A CLI newer than the registry checks it before using a feature, and
asks for a registry upgrade when the name it needs is missing: upgrading the image is the fix.

Then restart the API container and run `protostar auth status` (or any command that calls the registry): the
token from before the restart must still work.
