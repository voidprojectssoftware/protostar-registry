Feature: Each machine's harness setup is backed up as that machine's snapshot
  As a developer with more than one machine
  I want each machine's Claude Code setup kept in my registry as that machine's snapshot
  So that losing a machine does not mean rebuilding its setup

  A snapshot is one machine's configuration document, entry by entry, versioned on every change (ADR 0004,
  protostar-cli#26). Secret values are never stored: only their names. The CLI holds them back before sending;
  the registry refuses any that arrive anyway.

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in

  Scenario: A push is a new version, and the same setup again stores nothing
    When alice pushes her laptop's snapshot with model "opus"
    Then the push answers "created" at version 1
    When alice pushes her laptop's snapshot with model "opus"
    Then the push answers "unchanged" at version 1
    When alice pushes her laptop's snapshot with model "sonnet"
    Then the push answers "created" at version 2
    And alice's snapshot list shows her laptop at version 2
    And reading version 1 of her laptop's snapshot shows model "opus" and its hook script

  Scenario: No env or header value reaches the database
    When alice pushes her laptop's snapshot with an env value "vim", an MCP env value "plain-value" and a header "Basic abc123"
    Then the push is refused as a configuration secret naming "settings/env/EDITOR", "mcp/github/env/GITHUB_TOKEN" and "mcp/github/headers/Authorization"
    And the refusal does not hold "vim", "plain-value" or "Basic abc123"
    When alice pushes her laptop's snapshot with those values held back
    Then the push answers "created" at version 1
    And the database holds the names "EDITOR", "GITHUB_TOKEN" and "Authorization" and none of "vim", "plain-value" or "Basic abc123"

  Scenario: A secret in a hook script is refused by pattern type and never echoed
    When alice pushes her laptop's snapshot with a hook script holding a GitHub token
    Then the push is refused as a configuration secret naming "file/hooks/deploy.sh" with type "github-token"
    And the refusal does not hold the token
    And alice has no snapshots

  Scenario: A snapshot is of one of my registered machines, and only I see it
    When alice pushes a snapshot for a machine she never registered
    Then the push is refused as an unknown machine
    When alice pushes her laptop's snapshot with model "opus"
    Then bob has no snapshots
    And bob reading alice's laptop snapshot is refused as an unknown snapshot

  Scenario: Deleting a snapshot drops its history and keeps the machine
    Given alice pushes her laptop's snapshot with model "opus"
    And alice pushes her laptop's snapshot with model "sonnet"
    When alice deletes her laptop's snapshot
    Then alice has no snapshots
    And alice's laptop is still registered
    When alice pushes her laptop's snapshot with model "opus"
    Then the push answers "created" at version 1
