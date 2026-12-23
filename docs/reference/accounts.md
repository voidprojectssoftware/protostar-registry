---
sidebar_position: 4
title: Accounts, invites and tokens
---

# Accounts, invites and tokens

The numbers and rules behind signing in. [How sign-in works, and why](../explanation/sign-in.md) gives the reasons.

## Ways to sign in

| | `passkey` | `password` | `github` |
|---|---|---|---|
| Needs | An `https` address with a host name (`http://localhost` in development) | `https`. An IP address will do | A GitHub OAuth app |
| To join | An invite | An invite | An invite, or nothing with `GitHub__Registration=open` |
| JavaScript on the page | Yes, for the passkey prompt | No | No |
| To get back in | Another passkey, a recovery code, a recovery link | A recovery code, a recovery link | GitHub's own recovery. A recovery link on a registry that also offers one of the others |

`/login/password`, `/join/password` and `/account/password` answer `404` on a registry that does not offer a password. `/account` and
`/recover` answer `404` on one that offers neither passkeys nor a password.

## Accounts

- **A name** chosen at `/join` is 1 to 39 letters A to Z and digits, with single dashes, dots or underscores between them. It is unique
  whatever its case, among these names and the GitHub names the registry has seen. It cannot be changed.
- **An account that joined with GitHub** has its GitHub name, which follows GitHub at each sign-in.
- **Passkeys:** at most 20 for each account. `/account` lists them with a name and when each was last used.
- **Passwords:** one for each account, made by the registry. 26 characters, or 34 with a sign-in key, shown in groups of four. Case, spaces and dashes
  do not matter when it is typed.
- **Recovery codes:** eight, shown once when an account without GitHub is made. Each works once. A new set replaces the old.
- **A change at `/account`** needs a sign-in less than ten minutes old. The last way in to an account cannot be removed.
- **An administrator** can make, list and revoke invites, at `/invites` or from the CLI, and from the CLI list the accounts, make and remove
  administrators, make recovery links and close and open accounts ([Administration API](./administration-api.md)). A registry always keeps one
  open administrator. The first
  account on a registry is one, made without an invite (`SignIn__FirstAccountIsAdministrator`, on by default). Any other account is one only when
  `create-invite --admin`, `make-admin` or another administrator makes it one.
- **The first account:** while the registry has no account, its sign-in page links to `/join`, which makes the first account without an invite, with
  any provider the registry offers. A GitHub sign-in makes it without that page too. If two people make the first account at the same moment, one
  is the administrator, and the other is told that joining needs an invite now (or joins as an ordinary account where anyone may join). With
  `SignIn__Key`, the registry looks nothing up for a request that carries nothing it made, so only GitHub makes the first account without an invite.
- **A closed account** keeps everything it holds and its ways in, and nothing signs in to it: not a passkey, a password, GitHub, a recovery code or
  a recovery link. An administrator closes one from the CLI, or the operator with `close-account`, and opens it again the same ways
  ([ADR 0022](../architecture/decisions/0022-a-closed-account-keeps-its-data-and-nothing-signs-in-to-it.md)). The last open administrator cannot
  be closed, and a closed administrator does not count as one.
- **`/connect/userinfo`** answers `is_administrator`, `true` or `false`, so a client can tell whoever signed in that they are the administrator.

## Invites and recovery links

Both are links with a code after a `#`, which browsers do not send, so the code is not in a proxy's log. Each works once.

| | Made by | Good for | Form |
|---|---|---|---|
| Invite | An administrator at `/invites`, or from the CLI with `registry:admin`. No access token can | 7 days | `/join#<code>` |
| Invite | `create-invite`, on the server | 24 hours | `/join#<code>` |
| Recovery link | `create-recovery-link`, on the server, or an administrator from the CLI | 24 hours. A new one replaces the last | `/recover#<code>` |

An invite's code has 26 characters, or 42 with a sign-in key. A recovery code or link has 20, or 28. Someone whose browser runs no JavaScript pastes the
link on the page.

## Tokens

| | Made by | Lasts | Accepted at |
|---|---|---|---|
| Access token (`protostar_pat_...`) | `protostar auth token create`, by someone signed in | 90 days unless it says otherwise, at least 1 minute, at most 365 days | The API and `/mcp` |
| A CLI's sign-in | `protostar auth login` | An hour, renewed for up to 14 days at a time | The API |
| An MCP client's sign-in | A browser sign-in from the client | The same | `/mcp` only |

- An access token has 57 characters, or 89 with a sign-in key. It carries the name of a machine, and a read-only one is refused every change.
- An MCP client asks for the scope `registry:read` to read, or `registry` to write as well.
- The CLI asks for `registry:admin` as well to administer. Only an administrator's account is given it, and no other client may ask
  ([ADR 0021](../architecture/decisions/0021-administering-the-registry-needs-its-own-scope.md)).
- A revoked access token is refused from its next request. So is a CLI's or MCP client's sign-in that `--sign-out-everywhere` ended, and every
  token of an account that is closed, whether or not it has run out.
