---
sidebar_position: 5
title: Telemetry
---

# Telemetry

What the registry sends to an OpenTelemetry collector. It sends nothing until you
[give it an address](../self-hosting/operations/send-telemetry.md). The variables are in [Settings](./settings.md#telemetry).

## Signals

| Signal | What it holds |
|---|---|
| Traces | One for each request: the HTTP span, a span for each service method, the database and object store calls, and MCP tool calls. `/health` and `/alive` make none |
| Logs | Every log record, with the trace and span it was written in |
| Metrics | ASP.NET Core, HttpClient and the .NET runtime, and what the relay dropped |

A CLI that sends telemetry passes its trace along, so a command and the registry's work for it are one trace.

## What is sent, and what never is

**Sent:** names, ids, versions, counts, sizes, durations and outcomes. A skill's name, a memory file's relative path, project, machine and user ids,
`protostar.outcome=refused` and why, the parameterized SQL of a query, an object store key (made of ids), an exception's type and stack trace.

**Never sent:** file contents, session transcripts, memory text, skill or agent bodies, search text (every query-string value reads `Redacted`),
configuration values, tokens or secrets, authorization headers, git remote URLs, absolute local paths, SQL parameter values, and the messages of exceptions
that libraries throw, which can quote their input.

The acceptance suite checks this: it puts a marked text into a skill, a memory file, a transcript, a search and a remote URL's password, and fails if that
text or the user's token is anywhere in what was exported.

A collector still learns who did what: user and project ids, skill names, memory paths.

## Sampling

By default every trace the registry starts is kept, and a request that carries a `traceparent` follows its sender's decision. `OTEL_TRACES_SAMPLER` changes that.
Logs and metrics are not sampled.

## When the collector does not answer

Telemetry is sent in the background, in batches every few seconds. A batch the collector does not take is dropped. No request fails or waits for it.
With `Telemetry__FlushEachRequest`, each request's records are sent once its response is complete.

## Console logs

Outside `Development` the console has one JSON line for each record, with `TraceId` and `SpanId`, whether or not a collector is set.

## What operator commands send

One trace, whose root span is `Command.<command>` with `process.exit.code` and `protostar.outcome`; the command's log lines in that trace; and one set of metrics.
The root span's status is Error when the exit code is not 0. A command that crashes also logs `The <command> command failed.`

| | What happens |
|---|---|
| Exit code | The command's own, whatever the collector does |
| Time it adds | About 0.15 seconds with a collector that answers, 0.25 with one that refuses, and at most `Telemetry__CommandFlushTimeout` with one that never answers. Nothing is retried |
| `SIGTERM` | What was recorded so far is sent within the same limit, the root span with status Error and the description `SIGTERM`. The process then ends with 143. Spans still open are not sent |
| `SIGKILL` | Nothing is sent |
| Never sent | The invite or recovery link a command makes, and the account given to `make-admin`, `create-recovery-link`, `close-account` or `reopen-account` |
| Not sent | A setting that stops the registry before it is built, such as a missing token certificate. Only the console has it |

## The relay for CLIs

With an endpoint whose protocol is `http/protobuf` or `http/json`, a signed-in CLI may send its own traces and logs to `POST /v1/telemetry/v1/traces` and
`/v1/telemetry/v1/logs`. The registry forwards them to the same endpoint, with the same headers. Any user of the registry may, with a read-only access token too.
While it is on, `/v1/meta` lists `otlp-relay`. Otherwise the routes answer `404`. A signal the registry does not export itself is not relayed.

The registry stamps `protostar.owner.id` and `protostar.machine.id` on what a CLI sends, so no client can claim to be another. A CLI records what the registry
does: names, ids, counts and durations, never content.

| Answer | When |
|---|---|
| `202` | Accepted. In `inline` mode also when the forward was then dropped |
| `413` | Over `TelemetryRelay__MaxRequestBytes` |
| `429` with `Retry-After` | Over `TelemetryRelay__RequestsPerMinute`, counted for each caller in each instance |
| `503` | The queue is full. `queue` mode only |

Drops are counted by the metric `protostar.telemetry_relay.dropped`, by `protostar.telemetry.signal` and `protostar.telemetry.drop_reason`. A forward the
collector refuses or does not answer logs a warning.
