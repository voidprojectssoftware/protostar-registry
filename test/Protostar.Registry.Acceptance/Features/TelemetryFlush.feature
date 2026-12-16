Feature: The registry flushes its telemetry at the end of each request, when told to
  As the operator of a registry on a host that freezes between requests, such as AWS Lambda
  I want each request's spans and log lines exported before the host freezes
  So that a frozen or recycled instance does not lose what its last requests recorded

  registry#253, ADR 0015. With Telemetry:FlushEachRequest on, the registry force-flushes its tracer, logger and meter
  providers once each response has completed, to a collector on loopback. Here that is the run's own collector, and the
  registry's batch exporters are told to wait 10 minutes, so anything that reaches the collector within the scenario was
  sent by the flush: the scenario never flushes the host itself. A separate feature from Telemetry.feature because its
  Background starts a registry without the setting.

  Scenario: A streamed response's first bytes arrive at once, and its span and log line are exported once it ends
    Given a running registry that flushes its telemetry at the end of each request, with batches held for 10 minutes
    When a client reads the first bytes of a streamed response under a trace of its own, and only then lets it finish
    Then the first bytes arrived while the response was still open
    And the response finished with 200
    And without being flushed by the scenario, the collector holds that request's server span and its log record
