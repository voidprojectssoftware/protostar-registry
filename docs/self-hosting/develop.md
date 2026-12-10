---
sidebar_position: 4
title: Develop on the registry
---

# Develop on the registry

To change the registry's code you run it from source under .NET Aspire, which starts Postgres, the object
store and the API together with a dashboard. No image, no certificates to make, and no GitHub OAuth app
needed: in development the sign-in page offers a **Local dev user**.

## The short version

You need the **.NET 10 SDK** and **Docker**.

```bash
git clone https://github.com/voidprojectssoftware/protostar-registry.git
cd protostar-registry
dotnet dev-certs https --trust                  # once per machine: the API serves HTTPS
dotnet run --project src/Protostar.Registry.AppHost
```

The API is at `https://localhost:7443` (the dashboard prints its own, different address). From another
terminal:

```bash
curl -k https://localhost:7443/v1/meta
protostar auth login --provider dev             # the CLI's default registry is https://localhost:7443
```

On Linux, if the CLI reports a certificate error, `export SSL_CERT_DIR=$HOME/.aspnet/dev-certs/trust:/usr/lib/ssl/certs`
first.

## Tests

```bash
dotnet test test/Protostar.Registry.Tests          # unit tests, fast, no Docker
dotnet test test/Protostar.Registry.Acceptance     # end to end against Postgres and RustFS in Docker
```

## Where the details are

- [Getting started (development)](../getting-started.md): the GitHub OAuth app for local GitHub sign-in,
  running a second stack on another port, migrations and troubleshooting.
- [`AGENTS.md`](https://github.com/voidprojectssoftware/protostar-registry/blob/main/AGENTS.md): how the code
  is organised and how the tests are written.
- [How an issue becomes a change](https://github.com/voidprojectssoftware/protostar-registry/blob/main/docs/process/working-an-issue.md):
  branches, commits and pull requests.
