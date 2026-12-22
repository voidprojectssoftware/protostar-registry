---
sidebar_position: 1
slug: /
title: Protostar Registry
---

# Protostar Registry

The registry keeps what your coding agents learn and use, in a place you run: session transcripts, skills, custom agents, memory and settings.
The [`protostar` command](/cli) sends them from each of your machines and brings them back on another. An agent can also search and read them itself, over MCP.

You run your own. It is one container image, with Postgres, and an object store or a folder beside it. People sign in to it, and each sees only what is theirs.

## What do you want to do?

| I want to... | Go to |
|---|---|
| Try it, in ten minutes, and throw it away | [Your first registry](./try-it-locally.md) |
| Run one I keep | [Choose how to run it](./self-hosting/index.md) |
| Run one for my company, in its AWS account | [How to run a registry in your company's AWS account](./self-hosting/aws/index.md) |
| Upgrade mine | [How to upgrade a registry](./self-hosting/maintain.md) |
| Let somebody in, or get them back in | [How to invite people](./self-hosting/people/invite-people.md), [How to get somebody back into their account](./self-hosting/people/recover-an-account.md) |
| Connect Claude, or an agent in a container | [How to connect Claude or another MCP client](./connect/mcp-clients.md), [How to give an agent in a container your setup](./connect/containers.md) |
| Know what a setting does | [Settings](./reference/settings.md) |
| Know what is stored, and who can read it | [What is stored, and who can read it](./explanation/what-is-stored.md) |
| Understand how it works, and why | [How the registry works](./explanation/how-it-works.md) |
| Change its code | [Develop on the registry](./self-hosting/develop.md) |

If somebody else runs the registry you use, you need only [the CLI's documentation](/cli).
