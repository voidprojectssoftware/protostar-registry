Feature: An operator command exports its telemetry before it ends
  As the operator of a registry whose daily jobs run its commands
  I want each run's trace, log lines and metrics in my collector, above all when the run failed
  So that I can see that a job ran and why it did not finish, without reading the task's console

  registry#288. Every command here is a real process, `dotnet Protostar.Registry.Api.dll <command>`, exporting over OTLP/HTTP to
  loopback, with its batch exporters told to wait 10 minutes: whatever arrives was sent by the flush at its end.

  Rule: what arrives, and that the command ends as it would have

    Scenario: A command that succeeds
      Given an empty database
      When the operator runs "migrate" with a collector
      Then it exits as it does without a collector, with 0
      And the collector holds its trace: "Command.migrate", status "Unset", over the database's spans
      And in that trace the log line "Applied "
      And the command served nothing and added no sign-in client

    Scenario: A command that is refused another database's bucket
      Given a running registry, and an empty database whose registry is pointed at its bucket
      When the operator runs "compact-sessions" with a collector
      Then it exits as it does without a collector, with 1
      And the collector holds its trace: "Command.compact-sessions", status "Error", over the database's spans
      And in that trace the "Critical" log line "ObjectStore:Bucket"

    Scenario: A command that fails
      Given an empty database
      When the operator runs "compact-sessions" with a collector and a database that refuses connections
      Then it exits as it does without a collector, and not with 0
      And the collector holds its trace: "Command.compact-sessions", status "Error", over the database's spans
      And in that trace the "Error" log line "The compact-sessions command failed."
      And nothing exported holds the database password

    Scenario: A command that is stopped with SIGTERM, as Fargate stops a task
      Given an empty database
      When the operator stops "compact-sessions" with SIGTERM while it waits for a database that does not answer
      Then it exits as it does without a collector, with 143
      And the collector holds its trace: "Command.compact-sessions", status "Error"

    Scenario: Each signal is exported once
      Given an empty database
      When the operator runs "migrate" with an endpoint that answers
      Then the endpoint received "logs, metrics, traces"

  Rule: an endpoint that does not take the export costs the command seconds at most, and nothing else

    Scenario Outline: An endpoint that <endpoint>
      Given an empty database
      When the operator runs "migrate" with an endpoint that <endpoint>
      Then it exits as it does without a collector, with 0
      And it took at most 8 seconds longer than without one

      Examples:
        | endpoint                   |
        | accepts and never answers  |
        | refuses connections        |

  Rule: what a command writes for a program to read stays as it was

    Scenario: The migration script
      Given an empty database
      When the operator runs "migrate --script" with a collector
      Then it exits as it does without a collector, with 0
      And its standard output is the same, byte for byte
