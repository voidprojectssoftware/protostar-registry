---
sidebar_position: 9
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

### More than one dev user

The Local dev user is `dev`. To try the registry as several people, each with an account of their own, sign in
through `/login/challenge?provider=dev&user=NAME`: `user=priya` signs in as `priya` (shown as `priya (dev)`), a
different account from `dev` and from every other name. A name is lower-case letters, digits and `-`, at most 32
characters. With the CLI, run `protostar auth login --provider dev --no-browser`, and open the printed address in
a browser that first visited `/login/challenge?provider=dev&user=NAME&returnUrl=/`, or send the printed
authorize path as the `returnUrl` (URL-encoded) so one visit does both. Like the dev sign-in itself, this exists
only in Development; a registry in any other environment has no dev provider.

## See a CLI command and the registry in one trace

The dashboard receives the registry's traces and logs already. A CLI that sends its own (protostar-cli after
v0.12.0, which sends whenever an OTLP endpoint is set) joins them: the command's span, its requests, and the
registry's spans under each request, in one trace. When the API is ready the AppHost prints where the CLI's
settings are:

```text
  CLI telemetry into this dashboard: OTLP https://127.0.0.1:42783 (gRPC, the dashboard's API key in x-otlp-api-key).
    The variables, key included, are in /tmp/protostar-registry-7750-cli-telemetry.env (only you can read it):
    set -a; . /tmp/protostar-registry-7750-cli-telemetry.env; set +a        then run protostar in that shell.
```

So, in the terminal you run the CLI from:

```bash
set -a; . /tmp/protostar-registry-7443-cli-telemetry.env; set +a    # the file the AppHost named
export SSL_CERT_DIR=$HOME/.aspnet/dev-certs/trust:/etc/ssl/certs     # Linux: trust the development certificate
protostar skills push my-skill
```

Then open the dashboard's **Traces** page: `protostar skills push` is a trace with the CLI's `GET` and `POST`
spans and the API's `POST /v1/skills/`, `SkillPushService.Push` and database spans under them.

- The file holds `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_PROTOCOL=grpc` (the dashboard's endpoint is gRPC;
  the CLI's own default is `http/protobuf`) and `OTEL_EXPORTER_OTLP_HEADERS` with the dashboard's API key. The key
  is never printed, so it stays out of terminal scrollback; the file is readable by you alone.
- The endpoint and key are new each time the AppHost starts (on a port other than 7443 the endpoint's port is
  random too), so source the file again after a restart. To keep the key across restarts, set your own once:
  `dotnet user-secrets set AppHost:OtlpApiKey <a long random value> --project src/Protostar.Registry.AppHost`.
- The endpoint serves the ASP.NET Core development certificate, which the CLI trusts only with
  `dotnet dev-certs https --trust` and, on Linux, the `SSL_CERT_DIR` above.
- Leave the variables out of shells where you do not want the CLI to send: the CLI sends whenever
  `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

## See the documentation as you write it

The AppHost also serves this documentation site, with the pages in your checkout's `docs/` read in place. Save a
Markdown file and the page in the browser changes; nothing needs a restart. In a git worktree you see that
worktree's pages.

The site is its own repository and needs **Node.js 20 or newer**. Clone it beside this one, then start the AppHost:

```bash
git clone https://github.com/voidprojectssoftware/protostar-docs.git ../protostar-docs
dotnet run --project src/Protostar.Registry.AppHost
```

The first start installs the site's packages, so it takes longer. When the site is ready, the AppHost prints its
addresses:

```text
  Documentation: http://localhost:7480/registry   (from another machine: http://192.168.1.20:7480/registry)
```

The dashboard has the same links on the `docs` resource, and its console log shows a page that does not compile.

- **The CLI's pages** come from a `protostar-cli` checkout beside `protostar-docs`, live too. Without one they are
  fetched from GitHub when the site starts.
- **A checkout somewhere else:** set `PROTOSTAR_DOCS_DIR` to the path of your `protostar-docs`.
- **A second stack** (`PROTOSTAR_API_PORT`) serves its own docs on a free port, which it prints. Both can use the same
  `protostar-docs` checkout.
- **Other machines on your network can open the site.** The API and the dashboard stay on this machine only.
- **Without the checkout or Node.js** everything else starts as usual, and the AppHost prints how to get the docs.

The live site keeps running past a broken link. Before you open a pull request, run `npm run build` in `protostar-docs`,
which fails on one. It reads the `protostar-registry` and `protostar-cli` checkouts beside it, not a worktree.

## Tests

```bash
dotnet test test/Protostar.Registry.Tests          # unit tests, fast, no Docker
dotnet test test/Protostar.Registry.Acceptance     # end to end against Postgres and RustFS in Docker
```

## Where the details are

- [Set up GitHub sign-in and the database tools](../process/getting-started.md): the GitHub OAuth app for local GitHub sign-in,
  running a second stack on another port, migrations and troubleshooting.
- [`AGENTS.md`](https://github.com/voidprojectssoftware/protostar-registry/blob/main/AGENTS.md): how the code
  is organised and how the tests are written.
- [How an issue becomes a change](https://github.com/voidprojectssoftware/protostar-registry/blob/main/docs/process/working-an-issue.md):
  branches, commits and pull requests.
