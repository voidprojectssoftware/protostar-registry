---
sidebar_position: 3
title: How to get somebody back into their account
sidebar_label: Recover an account
---

# How to get somebody back into their account

Find what the person still has:

| They have | They do |
|---|---|
| Another device with a passkey | Sign in with it, and add a new passkey at `/account` |
| A recovery code | Open `/recover`, enter it, and make a new passkey or password on the page that follows |
| Neither | Ask you for a recovery link |
| Only a GitHub sign-in | Use GitHub's own account recovery. On a registry that also offers passkeys or a password, you can make a link |

## Make a recovery link

On the server, in your own terminal, with the person's name or account id:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-recovery-link octocat
```

Give the link to that person only. It signs in to the account once, within 24 hours. A new link replaces the last.

A closed account gets no link: [open it again](./close-an-account.md#if-they-come-back) first.

## If a device was stolen

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll create-recovery-link octocat --sign-out-everywhere
```

This also ends every sign-in the account has, in browsers, the CLI and MCP clients, and revokes its access tokens. Run it after a deploy, not during one: an instance of the old release does not know about it. If you ran it during
one, run it again and give out the newest link.

Then have the person, at `/account`:

1. Make a new passkey, or a new password.
2. Select **Remove every other passkey**. The recovery itself does not remove the old ones.
3. Make a new set of recovery codes, which replaces the old set.
4. Make new access tokens for their containers and CI.

If the page asks them to sign in again, more than ten minutes have passed. That is expected.

If the person has left rather than lost a device, [close the account](./close-an-account.md) instead: a recovery link ends their sign-ins, but
their passkey signs in again afterwards.
