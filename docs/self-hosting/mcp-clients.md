---
sidebar_position: 7
title: Connect an MCP client
---

# Connect an MCP client

The registry serves MCP at `/mcp`, so an agent can search and read your sessions, memory and agents without the
`protostar` CLI on its machine. Claude Code connects to it in one of two ways:

| Way | Use it when | What the agent may do |
|---|---|---|
| **Sign in with the browser** | The machine has a browser, or you can open a link on another one | Read, unless you ask for more |
| **An access token** | A container, a CI job, a machine over SSH, any client that takes a header | Whatever the token allows |

You need a registry that lists `mcp-endpoint` at `/v1/meta`, and `mcp-browser-sign-in` for the browser. Replace
`REGISTRY` below with the address people use to reach your registry, such as `https://registry.example.com`.

## Sign in with the browser

```bash
claude mcp add --transport http --client-id protostar-mcp protostar https://REGISTRY/mcp
claude mcp login protostar
```

`claude mcp login` opens the registry's sign-in page in your browser (on a machine without one, run it with
`--no-browser` and open the printed link elsewhere, then paste the address the browser ends on back into the prompt). Sign
in as you do for the CLI. Claude Code then holds a token for `/mcp` and renews it on its own; `claude mcp list` shows the
server as connected. Inside a session, `/mcp` does the same sign-in.

`protostar-mcp` is a client the registry creates for this. It signs in on a `localhost` address Claude Code listens on, the
same way the CLI does, so nothing needs registering.

### Reading or writing

A browser sign-in asks only to **read** (scope `registry:read`): the agent can search and read, and a tool that would change
something is refused with `403 insufficient_scope`, which tells the client to ask for the `registry` scope. To sign in for
writing from the start, give Claude Code the scope:

```bash
claude mcp add-json protostar '{"type":"http","url":"https://REGISTRY/mcp","oauth":{"clientId":"protostar-mcp","scopes":"registry"}}'
claude mcp login protostar
```

### What the token is good for

The token Claude Code receives is issued for `/mcp` and nothing else: the registry's HTTP API refuses it. In the other
direction, `/mcp` refuses the token from a `protostar auth login`, which was not issued for it. Each client signs in for what
it uses.

What a read-write sign-in writes, such as a memory file, is listed as written by a machine named `protostar-mcp`: all the
Claude Codes you sign in this way count as that one machine, as containers sharing one access token do.

## Use an access token

[Create an access token](./containers.md#1-create-a-token) on a machine that is signed in (`--read-only` for one that can
only read), then:

```bash
claude mcp add --transport http protostar https://REGISTRY/mcp --header "Authorization: Bearer $PROTOSTAR_TOKEN"
```

No sign-in follows: the header is the credential. A read-only token is refused every tool that may change something.

## Other clients, and claude.ai

Any MCP client that supports the MCP authorization specification (revision 2026-07-28) signs in the same way when it lets
you set the client id to `protostar-mcp` and uses a loopback (`localhost` or `127.0.0.1`) redirect. claude.ai's connectors
cannot yet: they sign in from Anthropic's servers with an `https` redirect and their own client identity, which needs the
registry to accept clients it did not create and to show you a consent page (registry#135), and they reach the registry
only over the public internet on port 443 ([Reachable from anywhere](./public-server.md)).

## When it does not connect

| You see | Because | Do |
|---|---|---|
| `Needs authentication` in `claude mcp list` | No sign-in yet, or it lapsed | `claude mcp login protostar` |
| `invalid_target` in the browser | The client asked for a token for another address | Check the URL you added ends in `/mcp` and is the registry's own address |
| `401` with `invalid_token` | A token from `protostar auth login`, or one for another registry | Sign in with `--client-id protostar-mcp` as above, or use an access token |
| `403` with `insufficient_scope` | A read-only sign-in called a tool that writes | Sign in with the `registry` scope as above |
| `403` with `foreign-origin` | A browser page on another site called `/mcp` | Add its origin to `Mcp__AllowedOrigins` if you mean to allow it |
