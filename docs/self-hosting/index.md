---
title: Self-hosting the registry
---

# Self-hosting the registry

This section shows how to run your own protostar registry, from a quick try on your laptop to a server
anyone can reach. Pick the situation that matches yours and follow that page from top to bottom.

## Pick your situation

| I want to... | Follow | What you need |
|---|---|---|
| Try it on my own computer, nothing else | [Try it on your machine](./try-it-locally.md) | Docker |
| Run it on a server on my home network | [A server on your home network](./home-server.md) | A Linux machine with Docker, a GitHub account |
| Run it on a public hostname, reachable from anywhere | [Reachable from anywhere](./public-server.md) | The above, plus a domain name and a reverse proxy with a TLS certificate |
| Change the registry's code | [Develop on the registry](./develop.md) | The .NET 10 SDK and Docker |

When it is running, [Upgrade, back up and restore](./maintain.md) covers looking after it, and
[Run it in a container](./containers.md) connects an agent in a container to it with an access token.

## What a registry is made of

A running registry is three containers on one Docker network:

| Container | Image | Holds |
|---|---|---|
| `protostar-registry` | `ghcr.io/voidprojectssoftware/protostar-registry` | The API the `protostar` CLI talks to |
| `protostar-postgres` | `postgres:18` | Users, skills, sessions, projects, search |
| `protostar-objectstore` | `rustfs/rustfs:1.0.5` | Session transcript content (any S3-compatible store works) |

The registry speaks HTTPS to the CLI: either it serves HTTPS itself, with a certificate you give it (a home
server), or a reverse proxy in front of it does (the public path). The one exception is the trial on your own
computer, where the registry runs in Development mode and accepts plain HTTP addressed to `127.0.0.1` or
`localhost` only.

## Sign-in: read this before you start

The registry has no passwords of its own. People sign in with their GitHub account, so **every registry you
host needs a GitHub OAuth app**, created by you, whose callback URL matches the address people use to reach
the registry:

| Path | Callback URL to give GitHub |
|---|---|
| Try it on your machine | none: it uses the local dev user instead (see the warning on that page) |
| A server on your home network | `https://<server address>:<port>/signin-github`, for example `https://192.168.1.50:7443/signin-github` |
| Reachable from anywhere | `https://<public hostname>/signin-github`, for example `https://registry.example.com/signin-github` |
| Develop on the registry | `https://localhost:7443/signin-github` (or the local dev user) |

The address must match exactly, scheme and port included. Use a separate OAuth app for each registry.

## Which version to run

Registry releases are listed at
[github.com/voidprojectssoftware/protostar-registry/releases](https://github.com/voidprojectssoftware/protostar-registry/releases).
Each release `vX.Y.Z` is published as the image tag `:vX.Y.Z`. These pages use `v0.3.0`, the first release that
serves the trial over plain HTTP and whose token-key script sets the files' mode; use the newest release when you
set up. With the GitHub CLI:

```bash
gh release list -R voidprojectssoftware/protostar-registry -L 1
```

A running registry reports its version at `/v1/meta`. The CLI is released separately, at
[github.com/voidprojectssoftware/protostar-cli/releases](https://github.com/voidprojectssoftware/protostar-cli/releases);
any CLI release works with any registry that serves the API version it needs, and the CLI says so when it
does not.

## The reference

These pages are the short way through. [Running the registry in production](../deploy/production.md) is the
full reference: every environment variable, the token keys, the reverse proxy, migrations and what data must
persist.
