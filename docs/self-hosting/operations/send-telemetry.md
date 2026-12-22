---
sidebar_position: 2
title: How to send telemetry to a collector
sidebar_label: Send telemetry
---

# How to send telemetry to a collector

Send the registry's traces, logs and metrics to an OpenTelemetry collector: the OpenTelemetry Collector, Grafana Alloy, Grafana Tempo, or a vendor's
address. Nothing is sent until you do this. [What is sent, and what never is](../../reference/telemetry.md#what-is-sent-and-what-never-is) says what the collector will learn.

You need the collector's address as the registry's container sees it: a container on the `protostar` network by its name, another machine by its host name or IP address.

## 1. Start a collector, if you have none

This one prints what it receives into its own log:

```bash
cd ~/protostar-registry
cat > otel-collector.yaml <<'EOF'
receivers:
  otlp:
    protocols:
      http:
        endpoint: 0.0.0.0:4318
exporters:
  debug:
    verbosity: detailed
service:
  pipelines:
    traces: {receivers: [otlp], exporters: [debug]}
    logs: {receivers: [otlp], exporters: [debug]}
    metrics: {receivers: [otlp], exporters: [debug]}
EOF
docker run -d --name protostar-otel-collector --network protostar --restart unless-stopped \
  -v "$PWD/otel-collector.yaml:/etc/otelcol-contrib/config.yaml:ro" \
  otel/opentelemetry-collector-contrib:0.141.0
```

Its address is `http://protostar-otel-collector:4318`.

## 2. Give the registry the address

Add it to `registry.env`, and remove the container:

```bash
cd ~/protostar-registry && . ./settings.sh
cat >> registry.env <<'EOF'
OTEL_EXPORTER_OTLP_ENDPOINT=http://protostar-otel-collector:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=home
EOF
docker rm -f protostar-registry
```

Then start the registry again with [the command you started it with](../home-server.md#6-start-the-registry). Everybody stays signed in.

Change it for your situation:

- **If the collector listens on 4317 (gRPC),** set `OTEL_EXPORTER_OTLP_PROTOCOL=grpc`. The registry then cannot relay the telemetry of CLIs.
- **If something already ships the container's log,** such as Alloy or Promtail, add `OTEL_LOGS_EXPORTER=none`, so that each line arrives once. The log lines carry `TraceId`,
  which finds the trace.
- **If the collector takes only traces,** as Tempo's own receiver does, add `OTEL_LOGS_EXPORTER=none` and `OTEL_METRICS_EXPORTER=none`.
- **If the collector wants credentials,** set `OTEL_EXPORTER_OTLP_HEADERS=Authorization=Bearer abc123`.
- **If there are too many traces,** keep a quarter with `OTEL_TRACES_SAMPLER=parentbased_traceidratio` and `OTEL_TRACES_SAMPLER_ARG=0.25`. A personal registry does not need this.

## 3. Check that it arrives

```bash
until curl -sk https://localhost:$PORT/health | grep -q Healthy; do sleep 2; done
curl -sk https://localhost:$PORT/v1/meta > /dev/null
sleep 10    # it is sent in batches
docker logs protostar-otel-collector 2>&1 | grep -E 'Name +: GET /v1/meta|-> service.name|-> deployment.environment.name' | sort | uniq -c
```

You should see `GET /v1/meta`, `service.name: Str(protostar-registry)` and your `deployment.environment.name`. In your own backend, search for the service `protostar-registry`.

If nothing arrives, check the address from inside the network. This should print `200`:

```bash
docker run --rm --network protostar curlimages/curl -s -o /dev/null -w '%{http_code}\n' -X POST \
  -H 'Content-Type: application/json' -d '{}' http://protostar-otel-collector:4318/v1/traces
```

A collector that is down never breaks the registry. What it would have sent is dropped.

## Decide about the telemetry of other people's CLIs

With an `http/protobuf` address, the registry also passes on the telemetry of every CLI that is signed in to it, so a laptop needs no route to your collector. On a
registry you share, other people's telemetry reaches it too. To turn that off, set `TelemetryRelay__Enabled=false`. To limit it, see
[the relay's settings](../../reference/settings.md#the-relay-for-clis).

## Stop sending

Remove the `OTEL_*` lines from `registry.env` and start the registry again the same way. Remove the collector from step 1 with
`docker rm -f protostar-otel-collector`.
