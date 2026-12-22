---
sidebar_position: 2
title: Your first registry
sidebar_label: Try it on your machine
slug: /self-hosting/try-it-locally
---

# Your first registry

In this tutorial we will start a registry on your own computer, back up a coding session to it, and read the session
back with its secret hidden. It takes about ten minutes, most of it downloading. At the end we remove everything.

You need:

- Linux, or macOS on Apple Silicon. On Windows, use a WSL 2 shell.
- [Docker](https://docs.docker.com/get-started/get-docker/), running.
- The `protostar` command, 0.16 or newer: [install it](https://github.com/voidprojectssoftware/protostar-cli#install-the-cli).

You do not need Claude Code or a GitHub account. We will make a sample session, and nothing of yours is read or sent.

:::warning Only for trying
This registry lets anyone who can reach it sign in with one click. We make it reachable from your own computer only. When you
want one to keep, follow [Choose how to run it](./self-hosting/index.md) instead.
:::

## 1. Make a folder to work in

Open a terminal, and stay in it until the end:

```bash
mkdir first-registry && cd first-registry
export PROTOSTAR_CONFIG_DIR="$PWD/protostar"
export PROTOSTAR_HARNESS_ROOT="$PWD/claude"
```

The last two lines keep this tutorial apart from any protostar or Claude Code setup you already have: `protostar` will look for
sessions in this folder and nowhere else. They last until you close the terminal, so do every step in this one.

## 2. Start the registry

A registry is three containers: a database, a store for session content, and the registry itself. First, a network for them:

```bash
docker network create first-registry
```

Then the database:

```bash
docker run -d --name first-registry-postgres --network first-registry \
  -e POSTGRES_USER=registry -e POSTGRES_PASSWORD=try-it -e POSTGRES_DB=registry \
  -v first-registry-postgres:/var/lib/postgresql \
  postgres:18
```

The store:

```bash
docker run -d --name first-registry-objectstore --network first-registry \
  -e RUSTFS_ACCESS_KEY=try-it-access -e RUSTFS_SECRET_KEY=try-it-secret \
  -v first-registry-objectstore:/data \
  rustfs/rustfs:1.0.5
```

And the registry:

```bash
docker run -d --name first-registry --network first-registry --restart on-failure \
  -p 127.0.0.1:7643:8080 \
  -e ASPNETCORE_ENVIRONMENT=Development \
  -e "ConnectionStrings__registrydb=Host=first-registry-postgres;Database=registry;Username=registry;Password=try-it;GSS Encryption Mode=Disable" \
  -e ObjectStore__ServiceUrl=http://first-registry-objectstore:9000 \
  -e ObjectStore__AccessKey=try-it-access \
  -e ObjectStore__SecretKey=try-it-secret \
  -v first-registry-home:/home/app \
  ghcr.io/voidprojectssoftware/protostar-registry:v0.23.0
```

Each command ends by printing a long id. Now we wait for the registry to make its tables, which takes a few seconds:

```bash
until curl -s http://127.0.0.1:7643/health | grep -q Healthy; do sleep 2; done; echo "The registry is up."
```

You will see `The registry is up.` Ask it what it is:

```bash
curl -s http://127.0.0.1:7643/v1/meta; echo
```

The answer starts like this. Notice the version, the one we asked for:

```text
{"service":"protostar-registry","version":"0.23.0","apiMajors":[1],"capabilities":["skills",
```

## 3. Sign in

```bash
protostar auth login --registry http://127.0.0.1:7643 --provider dev
```

Your browser opens for a moment, and the terminal says:

```text
Signed in to http://127.0.0.1:7643 as dev.
```

`dev` is a user that exists only on a registry for trying things. The command also made this registry the default for the commands
that follow.

## 4. Make a session

Claude Code writes each session to a file, one line of JSON for each message. We will write a short one ourselves, about a made-up
deploy, with a made-up password in it:

```bash
mkdir -p claude/projects/first-registry
cat > claude/projects/first-registry/11111111-2222-4333-8444-555555555555.jsonl <<'JSONL'
{"type":"user","sessionId":"11111111-2222-4333-8444-555555555555","cwd":"/tmp/first-registry","timestamp":"2026-01-05T10:00:00Z","uuid":"a1","parentUuid":null,"message":{"role":"user","content":"Why does the lighthouse deploy fail? I run it with DB_PASSWORD=correct-horse-battery"}}
{"type":"assistant","sessionId":"11111111-2222-4333-8444-555555555555","cwd":"/tmp/first-registry","timestamp":"2026-01-05T10:00:05Z","uuid":"a2","parentUuid":"a1","message":{"role":"assistant","content":[{"type":"text","text":"The lighthouse deploy fails because the migration runs before the database is ready. Wait for it first."}]}}
JSONL
```

## 5. Back it up

```bash
protostar sessions push
```

The end of the answer should look like this:

```text
╭──────────┬─────────┬───────┬───────────╮
│ Session  │ Kind    │  Sent │ Result    │
├──────────┼─────────┼───────┼───────────┤
│ 11111111 │ session │ 620 B │ backed up │
╰──────────┴─────────┴───────┴───────────╯
1 transcripts: 1 backed up (620 B sent), 0 already up to date. Registry: http://127.0.0.1:7643.
Everything backed up.
```

Now ask the registry what it holds:

```bash
protostar sessions list
```

You will see one session, titled `Why does the lighthouse deploy fail?`, with the name of your computer beside it.

## 6. Find it and read it

Search for a word from the conversation:

```bash
protostar search lighthouse
```

The session comes back, with the words around the match.

Then read the session. The start of its id is enough:

```bash
protostar sessions show 11111111
```

The output should look like this, with your computer's name and time zone:

```text
Why does the lighthouse deploy fail? I run it with DB_PASSWORD=[redacted:secret]
tmp · my-computer (ubuntu 22.04) · claude-code · 2026-01-05 10:00 to 2026-01-05 10:00
11111111-2222-4333-8444-555555555555 · 620 B, stored as 325 B
Skills used: none
Agents used: none of yours

You 10:00
  Why does the lighthouse deploy fail? I run it with DB_PASSWORD=[redacted:secret]

Assistant 10:00
  The lighthouse deploy fails because the migration runs before the database is ready. Wait for it first.
```

Notice the password: it reads `[redacted:secret]`. The registry recognised it and hid it as it answered.

Look at your own copy of the file, which did not change:

```bash
grep -o 'DB_PASSWORD=[a-z-]*' claude/projects/first-registry/*.jsonl
```

```text
DB_PASSWORD=correct-horse-battery
```

Remember that the registry has the same original in its store. It hides secrets when it shows a session, not when it stores one.
[What is stored, and who can read it](./explanation/what-is-stored.md) says exactly what that means.

## 7. Restart it

The session is in the store and the database, not in the registry's own container. Stop that container and start it again:

```bash
docker restart first-registry
until curl -s http://127.0.0.1:7643/health | grep -q Healthy; do sleep 2; done; echo "The registry is up."
protostar sessions list
```

The session is still there, and you are still signed in.

## 8. Remove everything

```bash
protostar auth logout
docker rm -f first-registry first-registry-objectstore first-registry-postgres
docker volume rm first-registry-home first-registry-objectstore first-registry-postgres
docker network rm first-registry
cd .. && rm -r first-registry
```

Close the terminal, so its two settings go too.

You started a registry, backed up a session, found it by a word in it and read it without its secret. From here:

- [Choose how to run it](./self-hosting/index.md), to run a registry you keep.
- [What is stored, and who can read it](./explanation/what-is-stored.md), before you send it real sessions.
- [How the registry works](./explanation/how-it-works.md), for the whole picture.
