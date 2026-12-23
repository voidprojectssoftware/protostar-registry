---
sidebar_position: 4
title: How to set and replace the sign-in key
sidebar_label: Set the sign-in key
---

# How to set and replace the sign-in key

With a sign-in key, the registry refuses made-up cookies and tokens without opening a database connection. **Most registries should not set it.** It is for a database that sleeps
while nobody uses it, such as Aurora Serverless. [The key that lets the database sleep](../../explanation/sign-in.md#the-key-that-lets-the-database-sleep) says what it does and costs.

## Set it on a new registry

Do this before the first account is made.

1. Make the key, and put it in your secret store. [Back it up](../back-up-and-restore.md) with the token certificates:
   ```bash
   openssl rand -base64 32
   ```
2. Set `SignIn__Key` to it, the same on every instance, and restart them.
3. Give it to `create-invite` and `create-recovery-link` too. The registry refuses what they make without it.
4. **If Docker runs the image,** override its health check to ask `/alive`. `/health` now needs an access token.

## Set it on a registry that has users

| Made before the key | After you set it |
|---|---|
| Browser sign-ins | People sign in again, once |
| CLI and MCP sign-ins made in a browser | Keep working |
| Invites nobody has used | Refused. Make them again |
| Recovery codes and links | Refused. People make new codes at `/account`, and you make new links |
| A code a client got moments before | Refused. The client signs in again |
| **Access tokens (`protostar_pat_...`), in containers, CI and configuration files** | **All refused with `401` until each is made again** |

If you accept that:

1. Set the key on every instance at the same time.
2. For each access token, revoke it and make a new one with the same name, which keeps its machine. Put the new value where the old one was:
   ```bash
   protostar auth token revoke ci
   protostar auth token create --name ci
   ```

While the key is set, the log says at every start, at Information, that older access tokens are refused. If it goes badly, remove the key. The old tokens then work again, and the new ones go on working.

## Replace it

**If the key leaked, do this at once.** Whoever has it can make a browser sign-in for anybody.

1. Set `SignIn__PreviousKey` to the old key and `SignIn__Key` to a new one, and restart every instance together. Every browser sign-in ends, theirs included. Access tokens and invites keep working.
2. If it leaked, what was made with a false sign-in is still there. Have people look for access tokens and connected clients they do not know, and revoke them. To end every CLI and MCP sign-in as well,
   [replace the token certificates](./token-keys.md#replace-them).
3. Remove `SignIn__PreviousKey` when the access tokens from before have been replaced or have run out, which takes at most 365 days. Remove the line: an empty value stops the registry.

Only one previous key is accepted. Replacing the key again refuses the tokens of the one before last. Without `SignIn__PreviousKey`, every access token made with the old key is refused.
