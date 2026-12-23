---
sidebar_position: 2
title: How to invite people
sidebar_label: Invite people
---

# How to invite people

An invite is a link that makes one account, once. Everybody needs one, except the first person on a new registry.

## Make the first administrator

On a new registry, the first account is the administrator's and needs no invite. Sign in right after the registry starts, before anybody else
can reach it:

```bash
protostar auth login --registry https://registry.example.com
```

The browser opens the registry's sign-in page, which says the registry has no accounts yet. Make the first account there, with any way in it offers.
A registry with GitHub alone makes it as you come back from GitHub.

If the registry has `SignIn__FirstAccountIsAdministrator=false`, or a `SignIn__Key` and no GitHub, make an invite for yourself instead. Run this on the
server, in your own terminal:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-invite --admin
```

Open the link it prints and make your account. The link works for 24 hours.

- **If it prints a code and no link,** the registry has no `PublicOrigin`. Paste the code at `/join` on your registry, or add `--url https://registry.example.com`.
- **If you want the link in a script,** `link=$(docker exec ... create-invite)` works: only the link goes to standard output. Do not do this in a CI job, whose log others can read.

If people have accounts already, make one of them an administrator, by name or account id:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll make-admin octocat
```

If two accounts have that name, it changes nothing and lists their ids. Run it again with the right one.

## Invite somebody

1. Sign in to your registry in a browser and open `/invites`.
2. Make an invite. If the person should be able to invite others, make it an administrator's.
3. Send them the link however you like. It works once, for 7 days.

They open it, choose how to sign in, and are in. If their browser runs no JavaScript, they paste the link on the page.

## Take an invite back

Revoke it at `/invites`. An invite that was used stays in the list with who used it.

An administrator [cannot read other people's data](../../explanation/what-is-stored.md#who-can-read-what). From the CLI an administrator can also
make a recovery link into someone's account ([Administration API](../../reference/administration-api.md)). For someone who is locked out, see
[How to get somebody back into their account](./recover-an-account.md). For someone who leaves, see
[How to close an account when somebody leaves](./close-an-account.md).
