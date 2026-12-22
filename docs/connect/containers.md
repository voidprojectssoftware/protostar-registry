---
sidebar_position: 2
title: How to give an agent in a container your setup
sidebar_label: In a container or CI job
slug: /self-hosting/containers
---

# How to give an agent in a container your setup

Bring your skills, agents and memory into a container or a CI job. It has no browser to sign in with, so it
uses an **access token** that you make once on a machine that is signed in.

You need a registry that lists `access-tokens` at `/v1/meta`, and the `protostar` CLI signed in to it.

## 1. Create a token

```bash
export PROTOSTAR_TOKEN=$(protostar auth token create --name ci)
```

The value is shown this once: keep it in your CI system's or orchestrator's secret store.

- Add `--read-only` for a container that should have your setup but never change it. It can pull; the registry refuses
  everything else.
- It works for 90 days. Choose another time with `--expires 12h` or `--expires 365d` (the most there is).
- The name is also the machine's name. Every container with this token shows up as one machine called `ci`.

## 2. Build an image with the CLI

```dockerfile
FROM debian:stable-slim
RUN apt-get update && apt-get install -y --no-install-recommends git curl ca-certificates \
 && curl -fsSL https://github.com/voidprojectssoftware/protostar-cli/releases/latest/download/protostar-linux-x64 \
      -o /usr/local/bin/protostar \
 && chmod +x /usr/local/bin/protostar
```

The binary needs glibc, so Alpine does not work.

Add Claude Code to the image too. It does not have to run first: protostar 0.5.0 and later only needs `claude` on `PATH`, or `CLAUDE_CONFIG_DIR`
set to the folder to use, and creates that folder. With neither, and no `~/.claude`, `protostar sync` exits `1` and says
what to do. Versions before 0.5.0 bring nothing and still exit `0`: add `mkdir -p /root/.claude` to the image for those.

Never put the token in the image: anyone who can pull the image could read it. Whoever has the token can read [everything its owner has stored](../explanation/what-is-stored.md).

## 3. Run it

```bash
docker run --rm -it \
  -e PROTOSTAR_TOKEN \
  -e PROTOSTAR_REGISTRY_URL=https://registry.example.com \
  my-agent-image bash
```

`-e PROTOSTAR_TOKEN` without a value passes it from your shell, so it is not in your shell history or the process
list. Then, in the container:

```bash
git clone https://github.com/you/project && cd project
protostar sync
```

That installs your skills and agents, and the memory of the project you are in. Run `protostar sync` again after the
work to send changes back. To have them sent as the agent works, run `protostar install-hooks` first.

**A registry with a certificate you made** ([home server](../self-hosting/home-server.md)): the container has to trust it too. Put
`protostar-registry.crt` in a folder of its own, and add:

```bash
  -v ~/.protostar-certs:/certs:ro -e SSL_CERT_DIR=/certs:/etc/ssl/certs \
```

## When it stops working

`protostar status` in the container names the token, when it expires, and whether it is read-only. A revoked or
expired token is refused with the same message. On your own machine:

```bash
protostar auth token list
protostar auth token revoke ci
protostar auth token create --name ci
```

A revoked token is refused from its next request on. A new token with the same name is the same machine.

## Several containers at once

One token for all of them is fine for work that only reads memory, or edits different projects. Containers that edit
the **same project's memory** at the same time should have a token each. With one token nothing is lost, but both
edits carry one machine's name, and a container that is gone before its next `sync` leaves its version only in the
registry's history. [ADR 0006](../architecture/decisions/0006-access-tokens.md) has the details.
