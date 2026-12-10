---
sidebar_position: 4
title: Getting started (development)
---

# Getting started (development)

How to run the protostar registry locally and sign in to it with the CLI. This covers the full
development loop: prerequisites, the one-time GitHub OAuth setup, running the stack under .NET
Aspire, and authenticating end to end.

The registry is the service users will sync their skills to; the [`protostar` CLI](/cli) is a separate,
disconnected client. (Sync is not built yet — today the working end-to-end path is **authentication**.)
You can run the registry on its own, but to exercise sign-in you will use both.

## Prerequisites

- **.NET 10 SDK**
- **A container runtime** (Docker or Podman) — Aspire starts Postgres in a container.
- **The ASP.NET Core HTTPS dev certificate**, trusted once:
  ```bash
  dotnet dev-certs https --trust
  ```
  The AppHost serves the API over HTTPS, as every environment but a local trial does (OpenIddict
  rejects plain HTTP except when addressed to localhost in Development), so this is required, not
  optional.

## One-time setup: GitHub OAuth app

Sign-in is federated to GitHub, so you need a GitHub OAuth app. Create it in the
**`voidprojectssoftware` org** (not your personal account) so the whole team can manage it.

1. Go to **`https://github.com/organizations/voidprojectssoftware/settings/applications/new`**
   (or: org → Settings → Developer settings → **OAuth Apps** → New OAuth App). You must be an org
   owner. Pick **OAuth App**, not GitHub App — the registry uses the OAuth App flow.
2. Fill in:
   - **Application name:** `protostar registry (dev)`
   - **Homepage URL:** `https://github.com/voidprojectssoftware/protostar-registry`
   - **Authorization callback URL:** `https://localhost:7443/signin-github`
     The API is pinned to `https://localhost:7443` in dev (see below), so this callback stays stable
     across runs. `/signin-github` is the GitHub handler's default callback path.
3. Create it, then **Generate a new client secret** and copy the secret immediately (shown once).
4. Store the credentials in the AppHost's user-secrets (they stay on your machine, never in the repo):
   ```bash
   cd src/Protostar.Registry.AppHost
   dotnet user-secrets set "Parameters:GitHubClientId" "<client id>"
   dotnet user-secrets set "Parameters:GitHubClientSecret" "<client secret>"
   ```

Without these, the stack still boots (the AppHost defaults the values to `placeholder`), but the
GitHub leg of sign-in will fail. Use a **separate** OAuth app per environment — make another one with
the production callback when you deploy, rather than reusing this dev app.

:::tip Not an owner of the `voidprojectssoftware` org?
Creating the app in the org is preferred so the whole team can manage it, but it
is not required to get sign-in working locally. If you cannot create an org app,
make the OAuth app under **your own GitHub account** (the
[new-OAuth-App page](https://github.com/settings/applications/new)) with the exact
same callback `https://localhost:7443/signin-github`. It works identically for
local development.
:::

## Run the registry

```bash
dotnet run --project src/Protostar.Registry.AppHost
```

This brings up Postgres and the API together and prints the **Aspire dashboard** URL. In the
dashboard you will see two resources, `postgres` and `api`. The API:

- is pinned to **`https://localhost:7443`** (a stable, non-proxied port — this is what `--registry`
  and the GitHub callback point at);
- applies EF Core migrations and seeds the `protostar-cli` OAuth client automatically on startup;
- exposes named links in the dashboard: **API reference (Scalar)** at `/scalar/v1`, **OpenAPI
  document** at `/openapi/v1.json`, **Service metadata** at `/v1/meta`, **OpenID configuration**, and
  **Health checks**.

> The dashboard runs on its own port (e.g. `https://localhost:17254`). That is **not** the API — point
> clients at the `api` resource URL (`https://localhost:7443`), not the dashboard.

To run a second stack beside the first (another checkout or worktree), give it another port:
`PROTOSTAR_API_PORT=7543 dotnet run --project src/Protostar.Registry.AppHost`. Its dashboard then takes
free ports instead of 17254, and the API URL is printed once it is ready. Point the CLI at it with
`--registry https://localhost:7543` and sign in with `--provider dev`: the GitHub callback names 7443,
so GitHub sign-in works only there.

:::info 📷 Screenshot slot — `img/aspire-dashboard.png`
The Aspire dashboard on first run, showing the `postgres` and `api` resources and
the named API links. Drop the image into `docs/img/` and replace this admonition
with: `![Aspire dashboard](./img/aspire-dashboard.png)`
:::

Quick check:

```bash
curl -k https://localhost:7443/v1/meta
# {"service":"protostar-registry","version":"0.1.0-alpha.0.N","apiMajors":[1]}
```

## Sign in with the CLI

Build the CLI from source (see [CLI → Build from source](/cli/develop/build-from-source)), then:

```bash
protostar auth login                 # defaults to https://localhost:7443
protostar auth login --provider github   # skip the chooser, go straight to GitHub
protostar auth status
protostar auth logout
```

`auth login` opens your browser to the registry's sign-in chooser, you pick GitHub (or `--provider`
skips the chooser), the registry federates to GitHub (a registry that offers only GitHub, as every one
outside Development does, skips the chooser by itself), and the resulting tokens are stored in
`~/.protostar/credentials.json` (owner-only permissions; override with `PROTOSTAR_CONFIG_DIR`).
Point at a different registry with `--registry <url>` or `PROTOSTAR_REGISTRY_URL`.
The CLI checks API compatibility (`/v1/meta`) on connect and refuses an unsupported major.

### Without a GitHub OAuth app: the local dev user

In the Development environment only, the sign-in chooser also offers **Local dev user**, which signs
you in as one fixed user (`dev`) with no upstream provider. Everything after that step is the real
flow: `/connect/authorize`, PKCE, the CLI's loopback callback, token issue and refresh, and user
creation. Use it to try the whole stack, or to let an agent test it, on a machine with no GitHub
credentials:

```bash
protostar auth login --provider dev
```

With `--no-browser`, the CLI prints the sign-in URL instead of opening it, so a script can complete
the sign-in with any HTTP client that follows redirects and keeps cookies.

On Linux, .NET only trusts the dev certificate when OpenSSL can find it. If the CLI reports a
certificate error, point it at the trust folder `dotnet dev-certs https --trust` writes:

```bash
export SSL_CERT_DIR=$HOME/.aspnet/dev-certs/trust:/usr/lib/ssl/certs
```

The provider is never registered outside Development.

## Tests

```bash
dotnet test
```

Registry integration tests use `WebApplicationFactory` and run database-free (they cover the API
surface, the sign-in chooser, and the OIDC discovery document). Database-backed acceptance scenarios
live in the CLI repo's Reqnroll suite.

## Database and migrations

The schema is EF Core (`RegistryDbContext`) plus OpenIddict's tables. Migrations apply automatically
on startup, in every environment (production included since #60), before the API serves requests. EF Core
locks the migrations history table while it migrates, so two instances starting together cannot both apply
one. See [Running the registry in production](./deploy/production.md#migrations).

Migration commands use the EF Core CLI tool. Install it once if you do not have it:

```bash
dotnet tool install --global dotnet-ef
```

To add a migration after changing the model:

```bash
dotnet ef migrations add <Name> --project src/Protostar.Registry.Api
```

A design-time factory (`RegistryDbContextFactory`) supplies a placeholder connection string so the
tooling can build the model without a running database.

## Releasing

The registry ships as a container image to GHCR, not a binary, built from the root `Dockerfile`.
release-please drives stable `:vX.Y.Z` + `:latest` images; the edge workflow pushes a rolling `:edge` and an
immutable `:sha-<short>` on every code change to `main`. To run the image, see
[Running the registry in production](./deploy/production.md). See
[How the registry works → Releasing](./concepts.md#releasing) for the version/release model.

## Troubleshooting

- **`'<' is an invalid start of a value` from the CLI** — you pointed `--registry` at something that
  returned HTML (commonly the Aspire dashboard port) instead of the API. Use `https://localhost:7443`.
- **First run logs `relation "__EFMigrationsHistory" does not exist`** — expected on an empty
  database: EF probes for the migrations table, finds none, then creates the schema. It only happens
  once.
- **Postgres logs `could not accept GSSAPI security context`** — harmless. The Npgsql client tries
  Kerberos/SSPI first on Windows, then falls back to password auth.
- **HTTPS / certificate errors** — run `dotnet dev-certs https --trust`.
- **GitHub sign-in fails or loops** — confirm the OAuth app's callback is exactly
  `https://localhost:7443/signin-github` and that the client id/secret are set in the AppHost's
  user-secrets.
