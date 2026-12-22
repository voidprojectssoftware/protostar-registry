# 0021. Administering the registry is an API, behind a scope of its own

- **Status:** Proposed
- **Date:** 2026-12-22
- **Issue:** registry#322 (epic registry#320). Extends ADR 0017 sections 3 and 4; builds on ADR 0006 (access tokens), ADR 0007 (MCP sign-in) and ADR 0020 (the first account is the administrator).

## Context

The owner made the CLI the front end of the registry (epic registry#320): "When a registry is first setup, we should be able to setup the
admin user and such from the CLI." Until now administering was a page (`/invites`, signed in with a browser) and three operator commands
run on the server (`create-invite`, `make-admin`, `create-recovery-link`). The CLI needs an API under `/v1` for the same things: who am I,
invites, accounts, administrators and recovery links.

Every client token today carries one of two scopes. `registry` lets the CLI, a read-write access token or a writing MCP client do anything
the account may. `registry:read` is for read-only access tokens and MCP sign-ins that only read. The MCP sign-in (ADR 0007) is the same
person in a browser, so if administering took nothing but `registry` and an administrator's account, an administrator's Claude Code
connector or claude.ai connector, an agent's access token in a container, or any agent with a writing MCP sign-in could make invites, make
administrators and make recovery links into other people's accounts. An agent acting for the administrator holds the administrator's
power, without the administrator choosing that.

## Decision

**Administering needs a scope of its own, `registry:admin`, which only the CLI's client may ask for and only an administrator's account
is given. The account must also be an administrator's at the moment of each request.**

### The scope

- `registry:admin` is registered with OpenIddict and is a permission of the seeded `protostar-cli` client only. `protostar-mcp`, a client
  signing in by its metadata document (claude.ai), and the Scalar UI do not have it, so OpenIddict refuses them the scope.
- `/connect/authorize` refuses `registry:admin` to an account that is not an administrator's with `error=access_denied` on the client's
  redirect, and issues no code. An account that is one gets it in the access and refresh tokens as usual.
- No access token carries it (ADR 0006 tokens carry `registry` or `registry:read`), and the administrator's endpoints refuse every access
  token, as the account endpoints do.
- A registry whose `protostar-cli` client was seeded before this release gets the permission at its next start: the seeder adds a
  permission a seeded client lacks, once, and writes nothing when it is there.

### The account, every time

The scope says the client was allowed to ask; it says nothing about now. Every administrator's service method asks the database whether
the caller's account is an administrator's (`InviteService`, `AdministrationService`), so an account whose administering was taken away
is refused from its next request, although its token still lists the scope until the sign-in is renewed or ends. A refresh keeps the scope;
it gives nothing, because the services ask.

### The answers a client branches on

| Caller | Answer |
|---|---|
| No token, or a refused one | `401` |
| An access token, read-only or not | `403` `sign-in-required` (a read-only one `read-only-access-token`) |
| A signed-in client without `registry:admin` | `403` `admin-scope-required`, with `WWW-Authenticate: Bearer error="insufficient_scope", scope="registry:admin"` (RFC 6750 section 3.1) |
| `registry:admin`, but the account is no administrator's now | `403` `not-an-administrator` |
| `registry:admin` and an administrator's account | The endpoint's answer |

### What the CLI does

1. On connecting, `GET /v1/account` with its ordinary sign-in (any token may ask) says who the person is and `isAdministrator`. This is how
   `connect` says "you are the administrator" on a new registry without asking for anything more (`/connect/userinfo`'s `is_administrator`,
   capability `userinfo-administrator`, says the same). The first account on a registry is an administrator's
   ([ADR 0020](./0020-the-first-account-is-the-administrator.md)), through the same `User.IsAdministrator` every check here reads, so it can
   administer from the CLI at once.
2. Before an administration command, it checks `administration` in `/v1/meta` `capabilities`, and asks for a registry upgrade when it is not
   there.
3. It keeps an administrator's sign-in apart from its everyday one. The first administration command on a machine, or one answered
   `403 admin-scope-required`, runs the usual browser sign-in for `protostar-cli` asking for
   `openid profile email registry registry:admin offline_access`, and stores that sign-in (its refresh token) beside the everyday one, used
   only by administration commands. Everyday commands, hooks and the CLI's own MCP server keep the sign-in without the scope, so nothing
   they do can administer.
4. A redirect back with `error=access_denied` means the account is not an administrator's: it says so and stores nothing.
5. `403 not-an-administrator` means the account stopped being one: it says so, and may drop the administrator's sign-in.

### What an administrator may do now

ADR 0017 section 3 said "An administrator cannot read other people's data and cannot reset their sign-in." The first half stands. The
second does not: the owner's scope for this story (registry#322) includes making a recovery link for an account, which signs in to it once.
So **an administrator is trusted as the operator is** for sign-in: the recovery link the operator could make on the server, an
administrator can make from the CLI. ADR 0017 section 4's cost ("whoever runs the server can get into any account") now reads "whoever runs
the server, or administers the registry". Every link made by an administrator is logged at Warning with both account ids, and never the link.

Also new: an administrator can take administering away from another, or from themselves. **A registry always keeps one administrator.** The
administrators' rows are locked (`SELECT ... FOR UPDATE`) in the transaction that removes one, so two administrators removing each other at
the same moment cannot both succeed: the second waits, finds itself no longer an administrator, and is refused. The last one is refused with
`409 last-administrator`. The operator's `make-admin` stays the way back in when every administrator is lost.

### The endpoints

`GET /v1/account`, `GET /v1/accounts`, `PUT` and `DELETE /v1/accounts/{id}/administrator`, `POST /v1/accounts/{id}/recovery-link`,
`GET` and `POST /v1/invites`, `DELETE /v1/invites/{id}`. Shapes and refusals are in
[the reference](../../reference/administration-api.md). They go through the services the page and the commands use (`InviteService`,
`AccountService.MakeAdministratorAsync`, `RecoveryService.MakeLinkForOperatorAsync`), so the rules are the same. An invite's link and a
recovery link are in the response only, with `Cache-Control: no-store`; they are in no log line, span or console line (ADR 0011). The links
are built from the request's origin, as the page of invites builds them, which is the public one once forwarded headers apply.

## Consequences

- An MCP client's token, an access token, and the CLI's everyday sign-in cannot administer, whatever account they belong to.
- The CLI signs in once more, in the browser, the first time someone administers from a machine, and keeps a second refresh token there.
- Taking administering away is immediate, whatever tokens the account holds.
- An administrator can get into any account with a recovery link. Choosing administrators matters as much as choosing who runs the server.
- One more query on each administrator's request, to ask whether the account is an administrator's. Administering is rare.

## Options considered

- *No scope: `registry` and an administrator's account.* Simplest for the CLI. Rejected: an administrator's MCP sign-in, and any agent using
  it, could administer (Context).
- *The scope alone, without asking the database.* Saves a query. Rejected: taking administering away would wait for the sign-in to end,
  up to 14 days.
- *Drop the scope silently for a non-administrator at `/connect/authorize`.* The CLI would get a token and find out at its first request.
  Rejected: `access_denied` at sign-in tells the person at once, and leaves no token that looks like more than it is.
- *One sign-in with `registry:admin` for everything the CLI does.* One refresh token. Rejected: it would hand the CLI's MCP server and hooks
  the power to administer.
- *Administrator endpoints by name as well as id,* as `make-admin` takes. Rejected for the API: a name can be two accounts'. The CLI lists the
  accounts and sends the id.

## Not verified

- The CLI's side (registry#320's CLI story) is not built yet; what it must do is above.
