---
sidebar_position: 1
title: How to set up GitHub sign-in and the database tools for development
sidebar_label: Set up for development
slug: /getting-started
---

# How to set up GitHub sign-in and the database tools for development

[Develop on the registry](../self-hosting/develop.md) starts the registry from source with a sign-in that needs nothing. This page is for what comes after: signing in with
GitHub, running two copies, and changing the database.

You need the .NET 10 SDK, Docker or Podman, and the HTTPS development certificate, trusted once with `dotnet dev-certs https --trust`. The registry is served over HTTPS in development too.

## Sign in with GitHub

1. Make an OAuth app. On the project's team, an owner makes it in the `voidprojectssoftware` organization, at
   [its new OAuth app page](https://github.com/organizations/voidprojectssoftware/settings/applications/new), so that the team can manage it. Anybody else makes one under
   [their own account](https://github.com/settings/applications/new), which works the same. It has to be an **OAuth App**, not a GitHub App.
   - **Application name:** `protostar registry (dev)`
   - **Homepage URL:** `https://github.com/voidprojectssoftware/protostar-registry`
   - **Authorization callback URL:** `https://localhost:7443/signin-github`
2. Select **Generate a new client secret** and copy it. It is shown once.
3. Store both in the AppHost's user secrets, which stay on your machine:
   ```bash
   cd src/Protostar.Registry.AppHost
   dotnet user-secrets set "Parameters:GitHubClientId" "<client id>"
   dotnet user-secrets set "Parameters:GitHubClientSecret" "<client secret>"
   ```
4. Start the registry, and sign in with a CLI:
   ```bash
   dotnet run --project src/Protostar.Registry.AppHost
   protostar auth login --registry https://localhost:7443 --provider github
   ```

Without the two values the registry still starts, and only GitHub sign-in fails. Do not use this app for a registry you deploy: each needs its own.

To try a CLI you built yourself, see [its guide](/cli/develop/build-from-source).

## Find your way around the dashboard

`dotnet run` prints the address of the Aspire dashboard. It is not the registry's address. Its `api` resource has links to the interactive API reference (`/scalar/v1`), the OpenAPI document
(`/openapi/v1.json`), `/v1/meta`, the OpenID configuration and the health checks. The first two exist only in development.

## Run a second copy

Another checkout or worktree needs another port:

```bash
PROTOSTAR_API_PORT=7543 dotnet run --project src/Protostar.Registry.AppHost
```

Its dashboard takes free ports, and the API's address is printed when it is ready. Sign in with `--registry https://localhost:7543 --provider dev`. GitHub sign-in works only on 7443, which its callback names.

## Sign in from a script

The local dev user needs no GitHub account, and everything after it is the real sign-in. With `--no-browser` the CLI prints the address to open and does not open it, so a script can finish the sign-in with any HTTP client that follows redirects and
keeps cookies:

```bash
protostar auth login --provider dev --no-browser
```

## Run the tests

```bash
dotnet test test/Protostar.Registry.Tests          # the domain only: no host, no database
dotnet test test/Protostar.Registry.Acceptance     # the real API, with Postgres and RustFS in Docker
```

## Add a database migration

1. Install the tool, once: `dotnet tool install --global dotnet-ef`.
2. Change the model, then:
   ```bash
   dotnet ef migrations add <Name> --project src/Protostar.Registry.Api
   ```

No database has to be running. The registry applies the migration when it next starts. Never change a migration that was released:
[why](../explanation/keeping-data-safe.md#it-migrates-itself-when-it-starts).

## How a release is made

The registry ships as a container image. [release-please](https://github.com/googleapis/release-please) keeps a release pull request, written from Conventional Commits. Merging it tags `vX.Y.Z` and pushes the image as `:vX.Y.Z` and `:latest`. Each code change
on `main` pushes `:edge` and `:sha-<short>`, with a version [MinVer](https://github.com/adamralph/minver) works out, such as `0.X.Y-alpha.0.N`. The CLI [does the same](/cli/develop/releasing) with a binary.

## If it does not work

| You see | Do |
|---|---|
| `'<' is an invalid start of a value` from the CLI | `--registry` names something that answers with a page, usually the dashboard. Use `https://localhost:7443` |
| A certificate error | `dotnet dev-certs https --trust`. On Linux, also `export SSL_CERT_DIR=$HOME/.aspnet/dev-certs/trust:/usr/lib/ssl/certs` |
| GitHub sign-in fails or goes round in circles | Check that the callback is exactly `https://localhost:7443/signin-github` and that both user secrets are set |
| `relation "__EFMigrationsHistory" does not exist` in the log of a first start | Nothing. The registry looked for the table before making it |
| `could not accept GSSAPI security context` in the Postgres log | Nothing. The driver tried Kerberos first, then the password |
