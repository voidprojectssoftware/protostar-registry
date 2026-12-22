---
sidebar_position: 1
title: How to connect Claude or another MCP client
sidebar_label: Claude and other MCP clients
slug: /self-hosting/mcp-clients
---

# How to connect Claude or another MCP client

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

A client that knows which machine it runs on can say so: a request carrying the header `Protostar-Machine: <machine id>`,
naming one of your machines (the ids `list_machines` gives), writes as that machine instead. A request naming a machine that is not one of yours is answered
`400` with problem `unknown-machine`. A connector that sends no such header, such as claude.ai, writes as the machine named
after it, as above.

The `protostar` CLI signs in for `/mcp` too (`protostar auth login`), and `protostar mcp` names its machine in that header.
The machine named `protostar-cli` that its sign-in stands in for is left out of the machine list while nothing was written
as it, so a computer set up with the CLI is listed once. It appears once an older CLI, which names no machine, writes as it.

## Use an access token

[Create an access token](./containers.md#1-create-a-token) on a machine that is signed in (`--read-only` for one that can
only read), then:

```bash
claude mcp add --transport http protostar https://REGISTRY/mcp --header "Authorization: Bearer $PROTOSTAR_TOKEN"
```

No sign-in follows: the header is the credential. A read-only token is refused every tool that may change something.

## claude.ai, and other clients the registry did not create

claude.ai (on the web, Desktop and mobile) can add your registry as a **custom connector**. You need a registry that lists
`client-consents` at `/v1/meta`, reachable from the public internet on port 443 ([How to run a registry on a public address](../self-hosting/public-server.md)):
claude.ai signs in from Anthropic's servers.

1. In claude.ai, open **Customize**, then **Connectors**, **Add**, **Add custom connector**, and enter `https://REGISTRY/mcp`.
   Leave the advanced settings alone: claude.ai finds out from the registry that it can sign in with its own client
   identity, a metadata document at `https://claude.ai/oauth/mcp-oauth-client-metadata`, and needs no client id from you.
2. Choose **Connect**. A window opens on your registry: sign in as you do for the CLI.
3. The registry shows a consent page: **Allow claude.ai to use your registry?** It names the client by its address
   (`claude.ai`), the name it gives itself (`Claude`), the account it will act as, where your browser goes next
   (`claude.ai`) and what it may do. Choose **Approve**. If you did not just start this yourself, choose **Deny**: nothing
   is issued.

claude.ai then keeps itself signed in (it asks for `offline_access`). It asks to read first; when it calls a tool that writes,
it is told to ask for `registry`, and you see the consent page again for that.

The registry remembers your answer for that client, so the next sign-in by claude.ai for the same access goes straight
through. To take it back, open `https://REGISTRY/client-consents` in a browser signed in to the registry and choose
**Revoke**, or `DELETE /v1/client-consents/{id}` from a signed-in client. A revoked client is refused on its next request and
has to ask you again.

Any other MCP client that signs in with a Client ID Metadata Document works the same way, as does Claude Code when you add the
server without `--client-id`: Claude Code's document only lists `localhost` addresses, so its consent page warns that any
program on your computer could claim to be it. Approve it only when you just ran `claude mcp login` yourself.

The registry fetches a client's metadata document only over `https`, from a public address, at most 5 KiB within 5 seconds.
If your clients' documents live on your own network, set `ClientMetadataDocuments__AllowPrivateAddresses=true`. To accept no
clients you did not create, set `ClientMetadataDocuments__Enabled=false`.

## When it does not connect

| You see | Because | Do |
|---|---|---|
| `Needs authentication` in `claude mcp list` | No sign-in yet, or it lapsed | `claude mcp login protostar` |
| `invalid_target` in the browser | The client asked for a token for another address | Check the URL you added ends in `/mcp` and is the registry's own address |
| `401` with `invalid_token` | A token from `protostar auth login`, or one for another registry | Sign in with `--client-id protostar-mcp` as above, or use an access token |
| `403` with `insufficient_scope` | A read-only sign-in called a tool that writes | Sign in with the `registry` scope as above |
| `403` with `foreign-origin` | A browser page on another site called `/mcp` | If you mean to allow it, set `Mcp__AllowedOrigins__0` to its origin, such as `https://app.example.com`, and `__1` for a second |
| `invalid_client` in the browser | The client's metadata document could not be fetched or is not valid; the page says why | Check the registry can reach the client's address on the internet |
| `Start again` after Approve | The consent page came from an earlier sign-in, or another browser | Start the connection again from the client |
