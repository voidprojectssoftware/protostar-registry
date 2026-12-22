---
sidebar_position: 1
title: How the registry works
slug: /concepts
---

# How the registry works

The registry keeps what your coding agents learn and use: session transcripts, skills, custom agents, memory and settings.
The `protostar` command on each of your machines sends them and brings them back. An agent can also read them straight from the
registry, over MCP.

## The pieces

```
protostar CLI --\                     /--> Postgres
MCP clients   ----https--> registry --
browser       --/                     \--> object store or folder
```

| Piece | What it holds |
|---|---|
| The registry | Nothing. It can be thrown away and started again, which is how it is upgraded |
| Postgres | People, projects, skills, agents, memory, the search index, and what is known about each session |
| The object store, or a folder | The content of sessions, which is most of the bytes |

Session content is kept outside Postgres because it is large and is written once and read seldom. A folder does as well as an object store
when there is one registry on one machine; an object store lets the cloud keep the content or several hosts share it. The keys are
the same in both, so a registry can move from one to the other later.

One database and one store belong together. The registry deletes stored content that its database does not know, so a registry pointed at another
one's store would delete it. A marker in the store prevents that: [Keeping data safe](./keeping-data-safe.md) has the story.

## The registry signs people in itself

The registry is its own OAuth 2 and OpenID Connect server, built on [OpenIddict](https://documentation.openiddict.com/). It owns the
accounts and issues the tokens. Who a person is, it learns from a passkey, a password it made for them, or GitHub.

The CLI never sees any of those. It opens your browser at the registry, you sign in there, and the registry sends the browser back to an
address on your own machine that the CLI listens on for that moment, with a code. The CLI exchanges the code for tokens. This is the
authorization code flow with PKCE and a loopback redirect
([RFC 8252](https://datatracker.ietf.org/doc/html/rfc8252)), and it is why the same sign-in works behind any proxy: the last step
happens on your machine, where no proxy sees it.

A container or a CI job has no browser, so it carries an access token that somebody who is signed in made for it.
[How sign-in works, and why](./sign-in.md) goes into the choices.

## The registry and the CLI have their own versions

They are released separately and are not pinned to each other. What holds them together is the API.

The API is served under `/v1`. The registry says at `/v1/meta` which major versions of the API it serves, and the CLI checks that when it
connects, so a mismatch is one clear message at the start and not a failure half way through. A change that breaks clients makes a new
major, served beside the old one for a time.

Within a major, features arrive release by release, and a registry that several people share can be older than somebody's CLI. So
`/v1/meta` also names the features this registry serves, its [capabilities](../reference/capabilities.md). The CLI looks for the name before it uses
the feature, and asks for a newer registry when it is missing. Names are only ever added within a major. A few features need a registry from a
certain release on, and the CLI says so and links to [the upgrade guide](../self-hosting/maintain.md).

The result: you can upgrade either one when it suits you. An older CLI goes on working against a newer registry for as long as its major is served.

## Where the reasons are written down

Each large decision has a record that says what else was considered: they are under "Design decisions" in the menu. The records describe the moment they were
written, and the other pages describe the registry as it is.
