---
sidebar_position: 7
title: Administration API
slug: /api/administration
---

# Administration API

The endpoints the CLI administers a registry with: who am I, invites, accounts, administrators and recovery links. Why it needs a scope of
its own: [ADR 0021](../architecture/decisions/0021-administering-the-registry-needs-its-own-scope.md). A registry that serves them lists
`administration` in [`GET /v1/meta`](./capabilities.md).

## Who may call them

`GET /v1/account` takes any token: a CLI or MCP sign-in, or an access token, read-only ones too.

Everything else needs the CLI's sign-in (`client_id=protostar-cli`) with the scope `registry:admin`, from an account that is an administrator's
when the request is made. Ask for it at `/connect/authorize` with `scope=openid profile email registry registry:admin offline_access`.

| Caller | Answer |
|---|---|
| No token, or one the registry refuses | `401` |
| An access token | `403`, problem `type` `https://protostar.dev/problems/sign-in-required` (a read-only one: `read-only-access-token`) |
| A sign-in without `registry:admin` | `403`, `https://protostar.dev/problems/admin-scope-required`, and `WWW-Authenticate: Bearer error="insufficient_scope", scope="registry:admin", error_description="..."` |
| `registry:admin`, from an account that is no longer an administrator's | `403`, `https://protostar.dev/problems/not-an-administrator` |

At `/connect/authorize`, an account that is not an administrator's asking for `registry:admin` is sent back to the client's `redirect_uri`
with `error=access_denied` and no code. Only `protostar-cli` may ask for the scope; any other client is refused it.

Refusals are problem details (RFC 9457): `{"type": "...", "title": "...", "status": 403}`. Branch on `type`, not `title`.
Times are ISO 8601 with an offset. Ids are UUIDs.

## Who am I

`GET /v1/account` → `200`

```json
{
  "id": "6f0c3a52-2a3b-4a8e-9a43-3a1e0f6a1c11",
  "name": "ada",
  "gitHubLogin": "ada",
  "isAdministrator": true,
  "joinedAt": "2026-12-22T10:15:00+00:00"
}
```

`name` is the name the account is known by. `gitHubLogin` is `null` for an account without GitHub.

## Accounts

`GET /v1/accounts` → `200`, every account, oldest first.

```json
{ "accounts": [ { "id": "...", "name": "ada", "gitHubLogin": "ada", "isAdministrator": true, "joinedAt": "..." } ] }
```

`PUT /v1/accounts/{id}/administrator`, no body → `200`, the account as above, now with `"isAdministrator": true`. Unchanged when it already was.

`DELETE /v1/accounts/{id}/administrator` → `200`, the account with `"isAdministrator": false`. The caller's own account too.

| Refusal | `type` |
|---|---|
| `404` no account has the id | `unknown-account` |
| `409` the account is the last administrator's (`DELETE` only) | `last-administrator` |

## Recovery links

`POST /v1/accounts/{id}/recovery-link`, body optional:

```json
{ "signOutEverywhere": true }
```

→ `201`, with `Cache-Control: no-store`:

```json
{
  "accountId": "...",
  "link": "https://registry.example.com/recover#<code>",
  "expiresAt": "2026-12-23T10:15:00+00:00",
  "signedOut": { "accessTokens": 1, "clientSignIns": 2, "clientTokens": 5 }
}
```

The link signs in to the account once, within 24 hours, and asks for a new passkey or password. A newer link replaces it. This is the
only time it is shown. `signedOut` is `null` without `signOutEverywhere`; with it, every browser, client sign-in and access token of the
account was ended, as `create-recovery-link --sign-out-everywhere` does.

| Refusal | `type` |
|---|---|
| `404` no account has the id | `unknown-account` |
| `409` the registry offers neither passkeys nor a password | `recovery-not-offered` |

## Invites

`GET /v1/invites` → `200`, every invite that can still be used and those of the last 30 days that cannot, newest first. Never a code.

```json
{
  "invites": [
    {
      "id": "...",
      "forAdministrator": false,
      "createdAt": "...",
      "createdBy": "ada",
      "expiresAt": "...",
      "state": "open",
      "usedBy": null
    }
  ]
}
```

`state` is `open`, `used`, `revoked` or `expired`. `createdBy` is `null` for an invite an operator's command made.

`POST /v1/invites`, body optional:

```json
{ "forAdministrator": true }
```

→ `201`, with `Cache-Control: no-store`:

```json
{ "id": "...", "forAdministrator": true, "expiresAt": "...", "link": "https://registry.example.com/join#<code>" }
```

The invite makes one account, within 7 days. This is the only time its link is shown.

`DELETE /v1/invites/{id}` → `204`.

| Refusal | `type` |
|---|---|
| `404` no invite has the id | `unknown-invite` |
| `409` it was used or revoked already | `invite-over` |

Every `type` above is under `https://protostar.dev/problems/`.

## Secrets

An invite's link and a recovery link are in the response only. The registry keeps a hash of the code, and writes neither the link nor the
code to a log, a span or the console. A recovery link made this way is logged at Warning with the ids of the account and the administrator.
