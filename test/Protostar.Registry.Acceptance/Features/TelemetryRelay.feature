Feature: The registry relays a signed-in CLI's telemetry to its own collector
  As a developer on a laptop or in a container with no route to a collector
  I want my CLI to send its telemetry through the registry I am already signed in to
  So that one sign-in covers it and no collector has to be exposed

  registry#175, ADR 0011. The registry here exports to the run's OpenTelemetry Collector over OTLP/HTTP (http/protobuf),
  so it relays what a signed-in client sends to /v1/telemetry/v1/traces and /v1/telemetry/v1/logs there, stamping every
  resource with the sender's user and machine. Each scenario sends spans and log records under trace ids of its own and
  reads only those back from the collector.

  Scenario: A read-only token's span reaches the collector stamped with its owner and machine, whatever the client claimed
    Given a running registry that relays telemetry to the collector
    And the user "alice" is signed in
    And alice has created the read-only access token "laptop"
    When alice's token "laptop" sends a span over OTLP protobuf claiming to be another owner and machine
    Then the relay answered 202
    And the collector holds that span, with its own trace and span ids, under alice's user id and the machine of the token "laptop"
    And the span kept the client's service name

  Scenario: A signed-in CLI's log record, sent as gzipped OTLP JSON, reaches the collector stamped with the machine it names
    Given a running registry that relays telemetry to the collector
    And the user "alice" is signed in
    And alice has registered a machine
    When alice sends a log record as gzipped OTLP JSON naming that machine
    Then the relay answered 202
    And the collector holds that log record under alice's user id and that machine

  Scenario: The relay refuses what it should not forward
    Given a running registry that relays telemetry to the collector
    And the user "alice" is signed in
    Then a span sent without signing in is answered 401
    And a span naming a machine alice has not registered is answered 400 with problem "unknown-machine"
    And a span sent as "text/plain" by alice is answered 415 with problem "telemetry-unsupported-format"
    And a body from alice that is not OTLP is answered 400 with problem "invalid-telemetry"

  Scenario: A request past the size limit is refused, as sent and once uncompressed
    Given a running registry that relays telemetry to the collector, taking at most 4096 bytes a request
    And the user "alice" is signed in
    Then a span from alice with 5000 bytes of attributes is answered 413 with problem "telemetry-too-large"
    And the same span from alice gzipped below 4096 bytes is answered 413 with problem "telemetry-too-large"

  Scenario: A caller past its rate is refused until the minute is up, and another caller is not
    Given a running registry that relays telemetry to the collector, taking 2 requests a minute from each caller
    And the users "alice" and "bob" are signed in
    When alice sends 2 spans
    Then alice's next span is answered 429 with problem "telemetry-rate-limited" and a Retry-After
    And bob's span is answered 202

  Scenario: A registry without an OTLP endpoint does not offer the relay
    Given a running registry
    And the user "alice" is signed in
    Then the meta does not list the capability "otlp-relay"
    And a span alice sends is answered 404 with problem "telemetry-relay-off"
    And a log record alice sends is answered 404 with problem "telemetry-relay-off"
