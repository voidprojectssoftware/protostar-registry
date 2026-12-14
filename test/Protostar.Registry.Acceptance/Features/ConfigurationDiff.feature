Feature: Comparing two machines' setups
  As a developer with several machines
  I want to compare my configuration across them
  So that I can spot drift before it bites me

  One diff, in the registry, for every client (ADR 0007, protostar-cli#27): two stored snapshots, or a stored snapshot
  and a machine as it is now, which is checked as a push is and never stored.

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in

  Scenario: Two machines' snapshots compared entry by entry
    Given alice's linux laptop has pushed a snapshot with model "opus"
    And alice's windows desktop has pushed a snapshot with model "sonnet", a changed hook script and an MCP server at "C:\Tools\db-mcp.exe"
    When alice diffs her laptop with her desktop
    Then the diff counts 1 equal entry
    And the diff lists "settings/model" as "changed" from "opus" to "sonnet"
    And the diff lists "mcp/db" as "only-right", marked machine-specific on the right for "a Windows drive path"
    And the diff lists "file/hooks/format.sh" as "changed" with a line diff
    And the diff marks "hooks/PostToolUse/Edit|Write" nowhere, since both sides have it the same

  Scenario: One side is a machine as it is now, and nothing is stored
    Given alice's linux laptop has pushed a snapshot with model "opus"
    When alice diffs her laptop with a document for her laptop with model "haiku"
    Then the diff lists "settings/model" as "changed" from "opus" to "haiku"
    And alice's laptop still has 1 snapshot version
    When alice diffs her laptop with a document for her laptop holding an env value "vim"
    Then the diff is refused as a configuration secret
    And alice's laptop still has 1 snapshot version

  Scenario: A machine that never registered, such as a read-only token's, can be the side as it is now
    Given alice's linux laptop has pushed a snapshot with model "opus"
    When alice diffs her laptop with a document for an unregistered machine that says it runs "windows"
    Then the diff's right side is "this machine" running "windows", with no version
    And the diff marks the laptop's hook script on the left, since the other machine runs Windows

  Scenario: Only my own snapshots can be compared
    Given alice's linux laptop has pushed a snapshot with model "opus"
    When bob diffs alice's laptop with alice's laptop
    Then the diff is refused as an unknown snapshot
