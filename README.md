# protostar-registry

The registry side of [protostar](https://github.com/voidprojectssoftware/protostar) —
the service that identified users sync their skills to, and that the refinement loop runs
against. This repo is the API + its datastore; the CLI is a separate, disconnected client.

protostar's loop: **use → sync → refine → suggest → adopt → use.** The registry is where
synced skills live, get tagged to a user, and route suggestions back.

## Status

Built incrementally, one ticket at a time (Jira project `PROT`). The first slice is
**authentication** (PROT-7): a user authenticates to the registry as an identified GitHub
user so their synced skills are tagged to them.

## Architecture

- **ASP.NET Core minimal API** (.NET 10), `src/Protostar.Registry.Api`.
- **Postgres + EF Core** for storage. (A graph store such as ArcadeDB is deferred to the
  lineage/refinement epic, where the skill DAG actually needs one.)
- **.NET Aspire** orchestrates local dev (`src/Protostar.Registry.AppHost`): it brings up
  Postgres and the API together with a dashboard, OpenTelemetry, health checks, and
  resilience defaults (`src/Protostar.Registry.ServiceDefaults`).
- **Auth = OpenIddict.** OpenIddict is the registry's own OAuth2/OIDC
  authorization server: it owns the `User` records and mints the tokens the CLI stores.
  People sign in with a passkey, a password the registry makes, or GitHub ([why](docs/explanation/sign-in.md)).
  The CLI authenticates with the Authorization Code flow + PKCE over a loopback redirect
  (RFC 8252).

### Endpoints

| Endpoint | Purpose |
|---|---|
| `/connect/authorize` | OAuth2 authorization (sends the user to sign in if they are not) |
| `/connect/token` | Exchange an authorization code (or refresh token) for tokens |
| `/connect/userinfo` | The identified user behind an access token |
| `/connect/logout` | End the session |
| `/.well-known/openid-configuration` | OIDC discovery document |
| `/v1/meta` | Service version, supported API majors and capabilities (the compatibility contract) |

## Versioning and CLI compatibility

The registry and the CLI version **independently** — each repo drives its own version from
git tags via [MinVer](https://github.com/adamralph/minver) and ships releases via
[release-please](https://github.com/googleapis/release-please). They are not lockstepped.

Compatibility is instead an **API contract**: the HTTP API is served under `/v1`, and
`GET /v1/meta` advertises the API majors the running registry supports
(`{ "apiMajors": [1] }`). The CLI targets an API major and checks it on connect, failing
with an upgrade hint on mismatch. A breaking wire change bumps the API major (a new `/v2`
group); the registry supports the current and previous major during a transition window.
Within a major, `/v1/meta` also lists `capabilities`, names for the features this build serves, so a newer
CLI can ask for a registry upgrade instead of failing on a 404 (see
[docs/reference/capabilities.md](docs/reference/capabilities.md)).

## Run your own registry

| I want to... | Go to |
|---|---|
| Try it on my own computer | [Your first registry](docs/try-it-locally.md) |
| Run one I keep | [Choose how to run it](docs/self-hosting/index.md) |
| Run one for my company, in its AWS account | [How to run a registry in your company's AWS account](docs/self-hosting/aws/index.md) |
| Upgrade mine | [How to upgrade a registry](docs/self-hosting/maintain.md) |
| Know what a setting does | [Settings](docs/reference/settings.md) |
| Know what is stored, and who can read it | [What is stored, and who can read it](docs/explanation/what-is-stored.md) |
| Change its code | [Develop on the registry](docs/self-hosting/develop.md) |

## Local development

[Develop on the registry](docs/self-hosting/develop.md) starts it with a sign-in that needs nothing, and
[docs/process/getting-started.md](docs/process/getting-started.md) adds GitHub sign-in and the database tools. The short version:

Requires the .NET 10 SDK and a container runtime (Docker/Podman) for Postgres.

The API is served over HTTPS (OpenIddict rejects plain HTTP), so trust the ASP.NET Core dev
certificate once:

```bash
dotnet dev-certs https --trust
```

```bash
# GitHub OAuth app (one-time): create one at https://github.com/settings/developers
# with callback URL https://localhost:<api-https-port>/signin-github, then:
cd src/Protostar.Registry.AppHost
dotnet user-secrets set "Parameters:GitHubClientId" "<client-id>"
dotnet user-secrets set "Parameters:GitHubClientSecret" "<client-secret>"

# Bring up Postgres + the API + the Aspire dashboard:
dotnet run --project src/Protostar.Registry.AppHost
```

The dashboard URL is printed on startup. On startup the API applies EF Core migrations and seeds the
`protostar-cli` public client, in every environment.

```bash
dotnet build      # build the solution
dotnet test       # run the integration tests
```

## Releasing

Same model as the CLI repo, but the artifact is a **container image** rather than a binary.

- **stable** — [Conventional Commits](https://www.conventionalcommits.org) drive a
  release-please Release PR; merging it tags `vX.Y.Z` and the workflow builds and pushes the
  image (root `Dockerfile`) to GHCR as `:vX.Y.Z` and `:latest`, stamped with that version.
- **edge**: every code change to `main` rebuilds and pushes a rolling `:edge` image, plus an
  immutable `:sha-<short>`,
  versioned by MinVer (`0.X.Y-alpha.0.N`). The `edge` tag does not start with `v`, so MinVer
  ignores it and the channels never collide.

To run the image (environment variables, keys, reverse proxy, a reference Compose file), see
[Choose how to run it](docs/self-hosting/index.md).

While pre-1.0, `bump-minor-pre-major` keeps breaking changes in the `0.x` range; cutting
`1.0.0` will be a deliberate choice.

## Repository layout

```text
protostar-registry/
├─ src/
│  ├─ Protostar.Registry.Api/             # ASP.NET Core minimal API: OpenIddict + GitHub + EF Core
│  ├─ Protostar.Registry.AppHost/         # Aspire orchestrator (Postgres + api)
│  └─ Protostar.Registry.ServiceDefaults/ # Aspire OTel / health / resilience defaults
├─ test/
│  └─ Protostar.Registry.Tests/           # integration tests (WebApplicationFactory)
├─ .github/workflows/
│  ├─ ci.yml                # build + test on PRs
│  ├─ release-please.yml    # stable: Release PR -> tag -> build + push GHCR image
│  └─ edge.yml              # edge: rebuild tip of main -> push rolling :edge image
├─ release-please-config.json
├─ .release-please-manifest.json
├─ Directory.Build.props    # MinVer git-tag versioning
└─ protostar-registry.sln
```
