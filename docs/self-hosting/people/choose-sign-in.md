---
sidebar_position: 1
title: How to choose how people sign in
sidebar_label: Choose how people sign in
---

# How to choose how people sign in

| | Password the registry makes | Passkey | GitHub |
|---|---|---|---|
| Works at an IP address | Yes | No | Yes |
| Needs | `https` | `https` and a host name that never changes | An OAuth app you make on GitHub |
| People join with | An invite | An invite | An invite, or a GitHub account alone |
| Good when | The registry is on your own network | It has a public name | Everybody has a GitHub account already |
| Since | v0.23.0 | v0.21.0 | Always |

You can offer more than one. List them in the order the sign-in page should show them, then restart the registry:

```
SignIn__Providers=passkey,github
```

If the registry finds something missing, it stops and names the setting. Its log says at each start what it offers, such as `Sign-in offers password. Registration is invite`.

## Use a password

```
SignIn__Providers=password
PublicOrigin=https://192.168.1.50
```

Someone with an invite chooses a name, and the registry shows them a password once, with eight recovery codes. They should save both in a password manager. They sign in with the password alone.

If you set neither `SignIn__Providers` nor `GitHub__ClientId`, a registry at an IP address does this by itself.

## Use passkeys

```
SignIn__Providers=passkey
PublicOrigin=https://registry.example.com
```

**Choose the host name for good.** When it changes, every passkey stops working, and each person needs a recovery code or a link from you.

If your machines do not trust the registry's certificate, use a password instead: browsers may refuse passkeys on a page with a certificate warning.

## Use GitHub

1. Make an OAuth app at [github.com/settings/applications/new](https://github.com/settings/applications/new), one for each registry. Its **Authorization callback URL** is exactly your registry's
   address, port included, with `/signin-github` after it:
   ```
   https://registry.example.com/signin-github
   ```
2. Give the registry its id and secret:
   ```
   GitHub__ClientId=...
   GitHub__ClientSecret=...
   ```
3. Decide who may join. With `GitHub__Registration=invite`, only people with an invite. With `open`, anybody with a GitHub account who can reach the registry. Without `SignIn__Providers`, it is `open` unless you say otherwise.

## Change it on a running registry

- **To close an open registry,** set `GitHub__Registration=invite`, then [make somebody an administrator](./invite-people.md#make-the-first-administrator). People who have an account keep it. The change is
  complete once every old instance has stopped.
- **To move from passwords to passkeys** when the registry gets a host name, set `SignIn__Providers=passkey,password`. People add a passkey at `/account`. Without the setting, the new address would offer passkeys only,
  and passwords would stop working.
- **During the upgrade that brings a new way to sign in,** an instance of the old release may answer a sign-in with an error until it is replaced.

[How sign-in works, and why](../../explanation/sign-in.md) gives the reasons, and [Accounts, invites and tokens](../../reference/accounts.md) the exact rules.
