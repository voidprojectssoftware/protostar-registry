---
sidebar_position: 4
title: How to close an account when somebody leaves
sidebar_label: Close an account
---

# How to close an account when somebody leaves

Closing an account keeps everybody out of it, and keeps everything in it. Nothing signs in to a closed account: not a passkey, its password,
GitHub, a recovery code or a recovery link. What it already holds stops working at once: its browsers, the CLI's sign-in, MCP clients such as
Claude Code and claude.ai, and its access tokens in containers and CI. Its skills, agents, memory and sessions stay.

You need to be an administrator, on a registry that can close accounts: the CLI says so when yours is too old.

## Close it

From the CLI, with the person's name or account id:

```bash
protostar registry accounts close octocat
```

`protostar registry accounts` lists the accounts, with **closed** beside a closed one. The first time you administer from a machine, the CLI asks you
to sign in again in the browser.

You cannot close the registry's last open administrator, your own account included. Make somebody else an administrator first
(`protostar registry admins add`).

Without the CLI, on the server, in your own terminal:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll close-account octocat
```

Run it after a deploy, not during one: an instance of the old release does not know about it. If you ran it during one, run it again.

## If they come back

```bash
protostar registry accounts reopen octocat
```

or on the server, `reopen-account octocat`. Their passkeys, password and GitHub sign in again, and they find everything as they left it. What they
held before is still ended: they sign in to the CLI and MCP clients again, and make new access tokens.

## What closing does not do

- It does not delete anything. To remove what the person kept, they or the operator delete it the usual ways before you close the account.
- It does not change their GitHub account or their devices. A passkey stays on their device and signs in to nothing while the account is closed.
- It does not stop someone reaching the registry's sign-in page. Who can reach the registry is the network's business.
