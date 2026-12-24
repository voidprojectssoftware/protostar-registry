Feature: The registry's telemetry: one trace per action, failures findable, no content
  As the operator of a registry
  I want each request to arrive at my collector as one trace, from the caller's span through the service to the
  database and the object store, with failures marked and their log lines carrying the trace id
  So that I can see where time went and what failed, without the telemetry backend ever holding what my users stored

  ADR 0011, "Proving it". The registry here is the real API over the run's Postgres and RustFS, configured as
  production and served by Kestrel over HTTPS, exporting over OTLP/HTTP (http/protobuf) to a real OpenTelemetry
  Collector container that writes OTLP JSON to a file. Each request is sent from inside a span the scenario started, as
  the CLI sends each request from inside its command span, so its HTTP client span's traceparent goes out with it and a
  scenario reads only its own trace however many others share the collector. The host's providers are flushed before
  the file is read.

  Background:
    Given a running registry exporting its telemetry to the collector
    And the user "alice" is signed in

  Scenario: A skill push is one trace, from the caller's span through the service to the database
    When alice pushes the skill "traced-skill" from inside a span of her own
    Then the push answered 201
    And the trace holds the server span "POST /v1/skills/" as the child of alice's HTTP client span, under her own span
    And the trace holds "SkillPushService.Push" as the child of the server span, with:
      | attribute                  | value        |
      | protostar.resource.kind    | skill        |
      | protostar.resource.name    | traced-skill |
      | protostar.resource.version | 1            |
      | protostar.outcome          | created      |
    And the trace holds a Client span of the "Npgsql" source under "SkillPushService.Push", with "db.system.name" "postgresql"
    And every span the registry made for the request has status Unset
    And every span of the trace names the service "protostar-registry" and the environment "acceptance"
    And the console holds no Information line of the request's database commands

  Scenario: Appending to a session reaches the object store in the same trace
    Given alice has registered the session "11111111-aaaa-4bbb-8ccc-000000000001"
    When alice appends a chunk to that session from inside a span of her own
    Then the append answered 200
    And the trace holds "TranscriptService.Append" as the child of the server span, with:
      | attribute         | value |
      | protostar.outcome | ok    |
    And the trace holds a Client span "S3.PutObject" under "TranscriptService.Append", with:
      | attribute       | value     |
      | rpc.system.name | aws-api   |
      | rpc.method      | PutObject |
    And "S3.PutObject" names the scenario's bucket and a key made of ids
    And the trace holds a Client span of the "Npgsql" source under "TranscriptService.Append", with "db.system.name" "postgresql"
    And every span the registry made for the request has status Unset

  Scenario: A failing store call is an Error trace with the exception, without the library's message, and an Error log in the same trace
    Given alice has backed up the session "11111111-aaaa-4bbb-8ccc-000000000002"
    And that session's content is gone from the object store
    When alice downloads that session from inside a span of her own
    Then the download failed with 500
    And the server span of the trace has status Error
    And "TranscriptService.CopyContent" has status Error with "error.type" "Amazon.S3.Model.NoSuchKeyException"
    And "S3.GetObject" has status Error and one "exception" event of type "Amazon.S3.Model.NoSuchKeyException" with a stack trace and no message
    And the store's own message "The specified key does not exist" appears nowhere in the collected telemetry
    And an Error log record carries the trace's id and the server span's id
    And that log record names the exception's type and not its message

  Scenario: A refused push is not an error: its spans stay Unset and say why
    Given alice has pushed the skill "refused-skill" twice
    When alice pushes "refused-skill" on base version 1 from inside a span of her own
    Then the push answered 409
    And the trace holds "SkillPushService.Push" as the child of the server span, with:
      | attribute         | value         |
      | protostar.outcome | refused       |
      | protostar.refusal | stale-version |
    And every span the registry made for the request has status Unset
    And alice's HTTP client span has status Error with "error.type" "409", as the HTTP conventions ask of a client

  Scenario: No content, search text, remote credential or token leaves the registry
    Given a canary made for this run
    When alice pushes a skill whose body holds the canary, from inside a span of her own
    And alice backs up a memory file holding the canary, from a checkout whose remote URL carries the canary as its password
    And alice backs up a session whose transcript holds the canary
    And alice reads that session back
    And alice searches for the canary and finds the session
    And alice searches for the canary over MCP
    Then each of those requests left a trace at the collector
    And no exported value holds the canary
    And no exported value holds alice's access tokens

  Scenario: No proof a token request carries leaves the registry, and a refused one is still logged
    Given a canary made for this run
    When alice signs in again with a code verifier that holds the canary, from inside a span of her own
    And alice asks for tokens with a refresh token that holds the canary, from inside a span of her own
    Then each of those requests left a trace at the collector
    And the refused request's trace holds a log record at Information or above that names "invalid_grant"
    And no exported value holds the canary
    And no console line holds the canary

  Scenario: An MCP tool call carries the agent's trace through the registry's MCP span to the service
    Given alice has pushed the skill "mcp-traced-skill"
    And alice is connected over MCP with an access token for it
    When alice's agent calls "list_skills" inside a span of its own
    Then the trace holds the Server span "tools/call list_skills" under the agent's span
    And the trace holds "SkillQueryService.List" under "tools/call list_skills"

  Scenario: A failing database save is an Error trace with an Error log in it, and the database's message is in neither the export nor the console
    Given a canary made for this run
    And the database refuses every new skill with the canary as its error message
    When alice pushes the skill "refused-by-database" from inside a span of her own
    Then the push answered 500
    And the server span of the trace has status Error
    And an Error log record carries the trace's id and the server span's id
    And no exported value holds the canary
    And the console wrote an Error line carrying the trace's id
    And the console wrote an Error line of the failed database command carrying the trace's id
    And no console line holds the canary
    And the console holds no Information line from the exporter's HttpClient or its resilience pipeline

  Scenario: An object store whose host does not resolve is an Error trace with an Error log in it, and the resolver's message is in neither the export nor the console
    Given the registry's object store is a host that does not resolve
    And alice has registered the session "11111111-aaaa-4bbb-8ccc-000000000003"
    When alice appends a chunk to that session from inside a span of her own
    Then the append answered 500
    And the server span of the trace has status Error
    And the trace holds the registry's Client span of the "System.Net.Http" source to that host, with status Error
    And an Error log record carries the trace's id and the server span's id
    And the resolver's message appears nowhere in the trace's spans, events or log records
    And no exported value holds the resolver's message for that host
    And the console wrote an Error line carrying the trace's id
    And no console line holds the resolver's message
