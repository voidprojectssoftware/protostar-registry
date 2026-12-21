# 0006. Access tokens for machines without a browser

- **Status:** Proposed 2026-12-12
- **Date:** 2026-12-12
- **Issue:** voidprojectssoftware/protostar-cli#158 (story 9.1 of epic protostar-cli#154)

## Context

The only way in is a browser sign-in that yields an access token and a refresh token, with one scope (`registry`)
that covers everything. A container has no browser, and a refresh token copied into one is rotated by the first
container that uses it. Some containers should also be unable to change anything.

The owner decided that read-only tokens exist (#154). The spec adds that the registry enforces read-only, that the
registry stores only a hash, and that a token's name is its machine.

## Decision

**A user can create named access tokens. A token acts as its user on the API until it expires or is revoked, and a
read-only token can only use endpoints marked as readable.**

### The token

- The value is `protostar_pat_` followed by 43 random letters and digits (256 bits, from the system's random number
  generator). The prefix lets secret scanners and our own `SecretRedactor` recognise it. With `SignIn__Key` set, 32 hexadecimal digits follow: a tag that shows the registry made
  it, so that a made-up one is refused without a lookup ([ADR 0017](./0017-sign-in-providers-are-configurable.md), section 8).
- It is returned once, by `POST /v1/access-tokens`. The registry stores its SHA-256. A slow or salted hash would add
  nothing: the value is random, so there is no dictionary to run, and the hash has to be looked up on every request.
- It is accepted in the `Authorization: Bearer` header only, never in a query string, which ends up in logs.
- It lives 90 days unless the caller asks for another time, from one minute to 365 days. **There is no token that never
  expires.** A forgotten container's token should stop working on its own, and once a year is a small price.
- A revoked, an expired and an unknown token get the same `401`, so the answer says nothing about which tokens exist.
  Each request looks the token up, so a revocation applies to the next request.

These are not OpenIddict tokens. OpenIddict issues tokens for a client after a sign-in and validates ours as signed
JWTs, which are long, hard to recognise and not looked up when used, so revoking one would not take effect until it expired.

### What a token may do

Every API endpoint uses one policy, `registry-api`. It accepts a signed-in user or a token that is not read-only.

**Read-only fails closed.** A read-only token carries the scope `registry:read` instead of `registry`. The policy
accepts that scope only on an endpoint marked `AllowReadOnlyTokens()`, so an endpoint nobody marked is refused with
`403`. The mark goes on each endpoint, never on a group and never by HTTP method: `POST /v1/projects/resolve` and
`POST /v1/transcripts/lookup` change nothing and are marked. An acceptance scenario walks every mapped endpoint,
checks it against a written classification, and calls each unmarked one with a read-only token.

**A token cannot manage tokens.** Creating, listing and revoking use a second policy, `registry-signed-in`, that
refuses every access token with `403`. The OAuth and sign-in endpoints never accepted these tokens and do not now,
`/connect/userinfo` included. A token can ask one thing about itself, `GET /v1/access-tokens/current`: its name,
whether it is read-only, when it expires, its machine, and its user's login. The CLI needs that to work at all.

### One token is one machine

A token has a machine id, made when the token is created. The CLI uses it, and the token's name, instead of an
identity of its own, so any number of containers with one token are one machine. **A new token with the name of an
earlier one takes over its machine id**, so replacing a token every 90 days does not add a machine each time. Only one
working token can have a name; creating a second is refused with `409` until the first is revoked or expires.

The registry does not check that a token sends its own machine id. A token acts as its user, and the user may name any
of their machines.

A read-only token registers no machine, because registering one is a write. It never appears in the machine list.

### Two containers with the same token at once

The machine id keys three things. None of them loses data, but two containers are told apart less well than two
machines are:

- **Memory.** A file's copy is keyed by machine and folder, so two containers with the same checkout path share one
  copy record. Both edits are kept as versions, because each push carries the version it was edited from. The copy
  then points at whichever was pushed last, and that is what other machines pull, as with two machines. The container
  that pushed first gets the other version beside its own as a conflict copy on its next `sync`. The conflict copy
  carries the token's name, which is also its own. (`MEMORY.md`, the index, is merged by line instead.) If that container is gone by then, its edit is only in the version
  history.
- **Deletions.** A memory file deleted in one container is recorded as deleted on that machine, though the other may
  still have it. If no other machine has the file, a new machine is not given it until someone edits it again.
- **Folder links and sessions.** A folder linked to a project is linked for every container that uses the same path.
  Sessions are keyed by their own id and never collide. Both are listed under the token's name.

Skills and agents do not use the machine id for versions. A push based on an old version is refused whoever sends it.

Give containers that edit the same project's memory at the same time a token each.

## Consequences

- A new endpoint that only reads must be marked, or read-only containers cannot use it. The scenario that walks the
  endpoints fails until the endpoint is classified, so this is noticed in the change that adds it.
- A read-write token can do anything its user can except manage tokens, including deleting skills. Narrower scopes
  can be added later as more scopes of the same kind.
- A database backup holds hashes, not usable tokens.
- Clients check the capability `access-tokens`. An older registry answers a token with a plain `401`.

## Options considered

- **OAuth client credentials.** Needs a client registration per container and still yields a JWT that outlives its
  revocation.
- **The OAuth device flow.** Still needs a person at every container start.
- **Deciding read-only by HTTP method.** Rejected: two reads are POSTs, and a future GET with a side effect would be
  open.
- **A machine per container.** Rejected in the spec: every short-lived container would leave a machine behind.
- **The CLI deriving the machine id from the token.** Needs no request, but a replaced token would be a new machine.
