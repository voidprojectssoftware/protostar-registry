---
sidebar_position: 3
title: What is stored, and who can read it
---

# What is stored, and who can read it

This page is for somebody deciding whether to trust a registry with real sessions. It was checked against the code.

In short:

- **A session backup is the original, byte for byte.** A password that was in the session is in the registry.
- **Secrets are hidden when the registry shows a session, not when it stores one.** The person who owns the session can ask for the original.
- **People cannot read each other's data through the registry.** Whoever runs the server can read all of it.
- **The registry does not encrypt what it stores.** Encrypting the disk or the bucket is up to whoever runs it.

## What a machine sends

| What | Stored as |
|---|---|
| **Sessions:** everything you typed, the agent's answers, and what its tools read and printed | The original bytes, compressed, in the object store or folder |
| **About each session:** title, first prompt, working folder, git branch, the file it came from, the skills and agents used | As it was, in Postgres. A secret in a title or first prompt is there unhidden |
| **About each project:** folder paths, the first commit's id, and the addresses of its git remotes | In Postgres. A remote's address is kept without its user part, so a password or token written into it (`https://user:token@host/owner/repo`) is not stored, as below |
| **Skills, agents and memory files,** with every earlier version | The original bytes, in Postgres |
| **Snapshots and configurations** of the agent's settings | In Postgres, with secrets left out, as below |
| **About each machine:** its name and operating system | As it was, in Postgres |

Sessions go with `protostar sessions push`, and after each turn once the hooks are installed. Skills, agents and memory go with `protostar sync` and the commands for each. What is known about a session, a project and a machine goes with them.

A git remote's address can carry a user name and a password or token. Nothing needs them: projects are matched by the address
without its user part. So the CLI drops the user part before it sends an address, the registry drops it again before storing, for
an older CLI that still sends it, and upgrading the registry drops it from every address stored before (registry#312). `https://alice:token@github.com/owner/repo` is kept as `https://github.com/owner/repo`,
`ssh://git@github.com/owner/repo` as `ssh://github.com/owner/repo`, and `git@github.com:owner/repo` as `github.com:owner/repo`. Each
still matches the same project as before. A copy made before the upgrade, such as a database backup, still holds what was stored then.

The search index is a second copy of the text of sessions and memory, in Postgres. Secrets the registry recognises are taken out of that copy before it is stored.

Settings are the one case where secrets are kept out. The CLI does not send the values of environment variables and MCP headers, or anything that looks like a
secret, and the registry checks again and refuses a document with one in it. A secret that neither recognises gets through.

## How secrets are hidden

When it shows a session, the registry looks for text with the shape of a known secret and puts `[redacted:<kind>]` in its place. It knows
private keys, JSON web tokens, bearer tokens, passwords in URLs and connection strings, the keys of AWS, Azure, GitHub, Google, Slack, Stripe, Anthropic and
OpenAI, its own tokens, and values given to a name such as `DB_PASSWORD` or `api_key`.

**It is a list of patterns, and it is not complete.** A password in the middle of a sentence is not recognised. Text it cannot check within five seconds is
hidden whole.

| Way of reading | Secrets hidden? |
|---|---|
| Search results | Always |
| MCP tools, which is how an agent reads | Always for sessions, skills, agents and memory. The tool that reads configurations can be told not to |
| `protostar sessions show` | Always |
| The HTTP API | Only when the request says `redacted=true`. **Without it, the answer is the original** |
| `protostar sync`, and the `pull` commands | No. They bring back the original skills, agents and memory, which is what they are for |

An access token that can only read can read originals through the HTTP API. Treat it as a key to everything its owner has stored. A browser sign-in for
MCP is narrower: it works at `/mcp` and nowhere else, so the sessions and memory it reads are redacted.

A better pattern in a later release hides more in what is already stored, because hiding happens on reading. The registry rebuilds its index for that by itself. The
stored original does not change.

## Who can read what

| Who | Can read |
|---|---|
| You, signed in, or with your access token | Everything of yours, originals included |
| Another person on the same registry | Nothing of yours. The registry answers as if it did not exist. There is no sharing |
| An administrator | Nothing of yours. They can invite people, see who invited whom, and choose the administrators. They can also make a recovery link into your account, as the operator can, which signs them in as you |
| Whoever runs the server, or can reach its database, its store, its settings or a backup | **Everything, of everybody** |
| An OpenTelemetry collector, if the operator set one | Names, ids, sizes and times, such as skill names and memory file paths. [No content](../reference/telemetry.md#what-is-sent-and-what-never-is) |
| GitHub, if people sign in with it | That somebody signed in to this registry |

The registry sends nothing to the people who make it.

## What protects the data

What the registry does:

- **On the way:** outside development it refuses its sign-in over plain HTTP. Behind a reverse proxy, the last stretch from proxy to registry is plain HTTP. So is the traffic to the database and the store in the guides, inside one Docker network.
- **Between people:** every query is limited to the signed-in person's own data. An automated check covers this for the API.
- **Sign-in secrets:** invites, recovery codes, access tokens and the passwords the registry makes are stored only as SHA-256 hashes. Of a passkey it stores the public key. A stolen database does not give these away.
- **Cookies:** the keys that seal browser sign-ins are in the database, encrypted with the token encryption certificate. With `SignIn__Key` they are not used.

What it does not do:

- **It does not encrypt sessions, skills or memory in storage.** Zstandard, which it uses, is compression, not encryption.
- **It does not record who read what** in a log made for audits. Requests are in its traces, if a collector is set, and those can be sampled or lost.
- **It has no limit on how long data is kept.** Sessions stay until their owner deletes them.

If you run one: use an encrypted disk or a bucket with encryption on, and guard the token certificates, which sign what people sign in with, and the settings file, which opens the database. [Guard the backups](../self-hosting/back-up-and-restore.md) as you do the registry, since they hold the same originals.

## Deleting

- **A session:** `protostar sessions delete` removes it, the sessions of its subagents, their index entries and their stored content. The registry keeps the session's id, so that a machine that still has the file does not send it again. If the store does not answer at that moment, the content goes in a later sweep, at the earliest a day after it was stored.
- **A memory file:** a plain delete keeps the earlier versions. `--all-versions` erases their text and keeps only hashes.
- **A skill or agent:** removing it removes all its versions.

Deleting does not reach a backup made earlier, or a bucket that keeps old versions of its objects. If a secret was in a session, change the secret. That
is the only sure remedy.

## About people

For each account the registry stores a name and the day it was made. For one that joined with GitHub it also stores the GitHub id, login, display name and
picture address. It asks GitHub for permission to read the person's profile and email address, and does not store the address in the account. GitHub's token for
that stays in the person's own browser cookie, encrypted.
