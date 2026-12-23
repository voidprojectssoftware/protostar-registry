# 0022. A closed account keeps its data, and nothing signs in to it

- **Status:** Proposed
- **Date:** 2026-12-22
- **Issue:** registry#315. Extends [ADR 0021](./0021-administering-the-registry-needs-its-own-scope.md) and ADR 0017 sections 3, 4 and 8; builds on ADR 0006 (access tokens) and ADR 0007 (MCP sign-in).

## Context

When somebody leaves, nobody could close their account. `create-recovery-link ACCOUNT --sign-out-everywhere` ended their sign-ins, but their
passkey, password or GitHub account signed in again straight afterwards. Only the network kept them out, so any registry with more than one
person had the gap. It was found while writing the security page for the AWS setup.

Two things make "ended at once" harder than it looks:

- A client's access token is a signed JWT, good until it runs out (an hour) unless something is looked up. On a registry that offers recovery,
  `ApiSignInTokenHandler` looks up the sign-in it came from; on one that does not (GitHub only), nothing is looked up at all.
- With `SignIn__Key`, a request opens no database connection until it carries proof (ADR 0017 section 8), so a check that needs the database
  must come after the credential has proved itself, or it would be refused for the wrong reason, or skipped.

The owner decided: closing is not a delete, a closed account can be opened again, and the last administrator cannot be closed.

## Decision

**An administrator closes an account, and opens it again. A closed account keeps everything it holds and its ways in, and nothing signs in to
it. Every credential's account is looked up on each request, so what it already holds stops at once; closing also ends those sign-ins, so
opening it again brings none of them back.**

### The model

`User.ClosedAt` (a nullable column, whole milliseconds, `null` while open). `User.Close(openAdministrators, now)` sets it and ends the account's
browser sign-ins (`SessionsEndedAt`), unless the account is the last open administrator's; `User.Reopen()` clears it. A closed account's
`CountsSignInAt` is always false. Closing a closed account changes nothing.

A closed administrator keeps `IsAdministrator`, for when it is opened again, but administers nothing and is not counted: the last-administrator
rule counts **open** administrators. Removing administering from a closed one is never refused.

### Each request, not only each sign-in

Every place a credential becomes an account asks whether the account is open, after the credential has proved itself:

| Credential | Where | What a closed account gets |
|---|---|---|
| Access token (`protostar_pat_`) | `AccessTokenHandler`, in the query that finds the token | `401 access-token-refused`, "The account this token signs in to is closed." |
| A CLI's access token | `ApiSignInTokenHandler`, on every registry, recovery or not | `401`, `WWW-Authenticate: Bearer error="invalid_token", error_description="..."` |
| An MCP client's access token | `McpTokenHandler` (an access token goes through `AccessTokenHandler`) | `401`, as for any token `/mcp` refuses |
| A code or a refresh token | `/connect/token` | `400 invalid_grant` |
| An access token at `/connect/userinfo` | `UserInfoAsync` | A challenge |
| A browser's cookie | `AccountService.OfBrowserAsync`, `FindIdAsync`, `DescribeAsync`, `AccountWaysInService` | No account: the browser signs in again, which is refused |

With `SignIn__Key`, each of these runs after the token, cookie or code has opened, which is the proof that lets the request open a connection,
so the path that is refused without the database (ADR 0017 section 8) refuses before any of them and lets nothing through. The scenarios run
with a key.

**Cost:** one indexed lookup by primary key on each request made with a client's JWT, which was not looked up before on a registry without
recovery. An access token's lookup gains a subquery in the query it already made.

### Every way in refuses it

A passkey that verified, a password, a recovery code and a recovery link each answer a page that says the account is closed and to ask an
administrator. It is said only to whoever got that far, so it tells a stranger nothing. Nothing is used up: the passkey's counter is not saved and
the code stays unused, so each works again once the account is opened. A GitHub sign-in to a closed account is refused with such a page, makes no
other account, and uses no invite it brought (`JoinRefusal.AccountClosed`). A recovery link is not made for a closed account (`409
account-closed`; `create-recovery-link` says to run `reopen-account` first).

### Closing also ends what it holds

Closing ends every browser sign-in, revokes every access token, and revokes every client sign-in with its codes, refresh and access tokens
(`AccountSignOut`, which `--sign-out-everywhere` now uses too), in the transaction that closes it. The lookup on each request is what makes the
closing take effect at once; the revocation is what keeps the old credentials dead after the account is opened again. Opened again, its owner
signs in again with a way in it kept, and makes new access tokens.

### Never the last open administrator

`CloseAccountAsync` locks the open administrators' rows (`SELECT ... WHERE "IsAdministrator" AND "ClosedAt" IS NULL FOR UPDATE`), as
`RemoveAdministratorAsync` now does too, then asks whether the caller is one of them. So of two administrators closing each other at once, or one
closing while another is removed, the second waits, counts again, and is refused (`403 not-an-administrator` when it is closed itself,
`409 last-administrator` when it would leave none). An administrator may close their own account when another open administrator is left.

### The surfaces

- **API:** `PUT /v1/accounts/{id}/closed` closes, `DELETE /v1/accounts/{id}/closed` opens; both answer the account. Every account the
  administrator's API answers carries `closedAt`. Same scope and checks as the rest of ADR 0021. Capability `account-closing`.
- **Operator:** `close-account ACCOUNT` and `reopen-account ACCOUNT`, by name or id as `make-admin`, through the same service and the same lock.
- **CLI:** `protostar registry accounts close` and `reopen` (protostar-cli ADR 0009), which check `account-closing` first, so an older registry
  is told to upgrade instead of answering `404`.

Every close and reopen is logged with the account's and the administrator's ids (a close at Warning), never anything else.

## Consequences

- Somebody who leaves is out from the moment the administrator's request returns, whatever they hold and however the registry is set up.
- Their skills, agents, memory, sessions and configurations stay, under the same id. Opening the account gives them back.
- A deploy in progress: an instance of the release before this one does not know the column, and lets a closed account in until the deploy ends.
  The operator's command says so, as `--sign-out-everywhere` does. After the deploy, the revocation done at closing still holds.
- One more query, so one more database connection on Lambda, per request made with a client's JWT, an MCP client's token or a refresh
  token (`StartupOnFirstUse.feature` counts them). A request without proof still opens none.

## Options considered

- *Delete the account.* Rejected by the owner: data stays, and a mistake is undone by opening it.
- *Only revoke, as `--sign-out-everywhere` does, and refuse the ways in.* Rejected: on a registry without recovery a client's JWT is never looked
  up, so it would work for up to an hour after closing; and a revocation that runs after the close commits leaves a gap.
- *Only look up the account, and revoke nothing.* Simpler, and opening the account would bring the CLI and access tokens back. Rejected: someone
  who left keeps credentials that wake again if the account is ever opened, which an administrator would not expect.
- *Delete the account's passkeys, password and recovery codes when closing.* Rejected: opening it again would need a recovery link, and the
  account's owner would lose the passkeys they still hold for no gain, as nothing signs in to it while it is closed.
- *Hide closed accounts from `GET /v1/accounts`.* Rejected: the administrator needs to see them to open them again; `closedAt` says which.

## Not verified

- `docs/explanation/aws-security.md` is not on `main` yet (registry#318). Its section on people should point at this decision once both land.
