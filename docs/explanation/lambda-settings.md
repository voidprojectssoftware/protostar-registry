---
sidebar_position: 5
title: Why the Lambda settings are what they are
sidebar_label: Why the Lambda settings
---

# Why the Lambda settings are what they are

Two things set AWS Lambda apart from a server. An instance is frozen between requests, so nothing that runs on a timer runs. And the database behind it, Aurora Serverless, pauses when nobody
uses it, and any connection wakes it for at least five minutes. Most of [the settings for Lambda](../self-hosting/aws-lambda.md) follow from one of these.

## Not waking the database

A stranger who can wake the database with one made-up token, and does so every five minutes, keeps it awake and makes you pay. Two settings together prevent that. `Startup__Checks=first-use` lets an instance start without a
connection, and `SignIn__Key` lets it refuse what it did not make without one. The database connections that the first request to a new instance opens:

| First request, with `first-use` | Without the key | With it |
|---|---|---|
| `/login` with a made-up cookie | 3 | 0 |
| `/login` with a real cookie | 2 | 0 |
| An API call with a made-up access token | 2 | 0 |
| `/join` with a made-up invite | 2 | 0 |
| `/join` with a real invite | 3 | 2 |
| `/connect/authorize` from a signed-out browser | 3 | 0 |
| `/connect/token` with a made-up code or refresh token | 2 | 0 |
| `/health` | 2 | 0, since it needs a token |
| Starting a passkey sign-in or join, a passkey answer that names no account the key made, a made-up recovery code, `/account` from a signed-out browser | not measured | 0 |
| Anything else without a cookie, token or code the registry made | | 0 |

What still wakes it is a real sign-in, because the account has to be looked up, and every request from somebody signed in. That is what it is for.

A route that forgets to ask for proof is answered `401` with the problem `proof-required`, and the log names the route.

The key brings one more thing: a recycled instance signs nobody out, because browser sign-ins no longer depend on keys kept in the database.

## A registry that checks on first use

A registry normally checks its schema and its store, adds its own sign-in clients and reads its keys before it serves. That takes 6 connections, or 5 with a sign-in key, whatever the first request asks for. With
`first-use`, the same checks run before the first connection or bucket call that a request needs, and share one connection. Requests that need nothing from the database, such as `/alive`, `/v1/meta`, `/login` and
discovery, open none.

The gate stands where a connection opens and where the bucket is called, not in a list of routes, so no request, MCP call or background worker goes around it. Requests that arrive together wait for one run.

| When the checks | A request gets | Then |
|---|---|---|
| **Refuse:** a migration is pending or unknown, or the bucket is another database's | `503`, problem `startup-refused` | Each request gets the same at once, without a connection. After a minute the next one checks again, so a fix works without a new deploy |
| **Do not complete:** the database or S3 did not answer, or it took over a minute | `503`, problem `registry-starting`, `Retry-After: 5` | The next request tries again. A database that is waking up is waited for, so this is rare |

The process does not exit, as it would elsewhere. `/alive` stays green on purpose: it says that the process runs, and the adapter would otherwise never let a request through. The price is that a deploy which looks only at `/alive` and
`/v1/meta` does not notice a refused database.

The mark in the bucket costs each instance one `GetObject` of 37 bytes before it first uses the database or the bucket. Only the first instance on an unmarked bucket does more: at most 13 small calls, one of them a write. Several at
once agree on one mark.

## No connection pool

Npgsql closes idle connections on a timer. A frozen instance runs no timers, so one that served a single request can hold a connection open, and Aurora awake, until Lambda recycles it. `Pooling=false` avoids it, at the cost of a
connection for each request. If that is too slow, use a small pool, `Maximum Pool Size=2`, with a short `idle_session_timeout` on the database, so that Postgres closes what was left open.

## An address that comes from a setting

The Lambda Web Adapter connects from loopback and passes on the client's headers. The registry trusts loopback, so without `PublicOrigin` a client could send `X-Forwarded-Host` and have the registry name an address of its own choosing in its issuer, its GitHub callback and its MCP metadata.

## Four million bytes

Lambda takes at most 6,291,456 bytes of buffered request. A binary body arrives in base64, a third larger: 4,000,000 bytes become 5,333,336, which leaves room for the headers. JSON is not encoded again, but one number for every route is simpler.

With these limits, the registry refuses a request that is too large itself, with a `413` that a client understands, and not Lambda with an error that it does not. It also tells the CLI its limits, so the CLI makes its requests smaller.

What it costs: a skill version over about 3.9 MB of files, or a configuration document over about 2.9 MB, cannot be sent. A piece of a session over 4,000,000 bytes compressed is refused until the CLI cuts pieces by the limit it is told.

## Telemetry after each request

Elsewhere, telemetry leaves in batches every few seconds. Here a batch waits for the instance to be thawed, and is lost when it is recycled. So each request's records are sent as soon as its response is complete, which does not hold back a streamed answer.

That is a wait on each request, so it is allowed only to loopback. Its limit is 0.2 seconds here and not the usual 5, because OpenTelemetry's .NET library sometimes misses that a flush has finished and looks again a second later, and Lambda bills that second. Reaching
the limit does not stop an export that is under way. Metrics are not bound by it: a forwarder that accepts and never answers holds them for `OTEL_EXPORTER_OTLP_TIMEOUT`, 10 seconds unless set.

The relay for CLIs forwards within the request for the same reason. Its rate limit is counted in each instance, and an instance serves one request at a time, so it limits nobody here.
