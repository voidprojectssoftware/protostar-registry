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

There is no way around the OAuth app on a registry you keep. A registry in Production mode offers GitHub as its
only sign-in, and the [access tokens](./containers.md) that let a machine without a browser connect are created
by someone who has already signed in, so they come after the first GitHub sign-in, not instead of it. The
local dev user exists only in the Development mode the trial uses.

## What it runs on

Anything that runs Docker with Linux containers. A registry with a few users needs little: the three containers
use about 200 MB of memory when idle, and the images take about 1.5 GB of disk, plus whatever your sessions
take.

| Machine | Works? |
|---|---|
| Linux on x86-64 (amd64) with Docker Engine | Yes. This is what the pages are written for and tested on. |
| Windows 10 or 11 with Docker Desktop (WSL 2 backend) | Expected to, not yet tested. Run the commands in a WSL 2 shell (Ubuntu, for example), not PowerShell. |
| macOS on Intel with Docker Desktop | Expected to, not yet tested: it is the same amd64 image. |
| macOS on Apple Silicon with Docker Desktop | Expected to under emulation, not yet tested: the registry image is published for `linux/amd64` only, so Docker Desktop runs it through Rosetta or QEMU and prints a platform warning. It is slower to start; Postgres and the object store run natively. |
| Linux on arm64 (Raspberry Pi, Graviton, Ampere) | Only with amd64 emulation installed (QEMU binfmt); without it the registry container fails with `exec format error`. |

A native `linux/arm64` image is tracked in
[#117](https://github.com/voidprojectssoftware/protostar-registry/issues/117). The machine needs no .NET; the
`protostar` CLI that connects to the registry runs on Linux, macOS and Windows.

## Which version to run

Registry releases are listed at
[github.com/voidprojectssoftware/protostar-registry/releases](https://github.com/voidprojectssoftware/protostar-registry/releases).
Each release `vX.Y.Z` is published as the image tag `:vX.Y.Z`. The examples on these pages say `v0.3.0`, the
first release that serves the trial over plain HTTP and whose token-key script sets the files' mode; **use the
newest release** in its place. To print its tag:

```bash
curl -fsSL https://api.github.com/repos/voidprojectssoftware/protostar-registry/releases/latest | grep -m1 '"tag_name"' | cut -d'"' -f4
```

or, with the GitHub CLI, `gh release list -R voidprojectssoftware/protostar-registry -L 1`.

A running registry reports its version at `/v1/meta`. The CLI is released separately, at
[github.com/voidprojectssoftware/protostar-cli/releases](https://github.com/voidprojectssoftware/protostar-cli/releases);
any CLI release works with any registry that serves the API version it needs, and the CLI says so when it
does not.

## The reference

These pages are the short way through. [Running the registry in production](../deploy/production.md) is the
full reference: every environment variable, the token keys, the reverse proxy, migrations and what data must
persist.
