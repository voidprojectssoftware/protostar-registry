Feature: A named configuration is one setup for any machine
  As a developer with several machines
  I want a named configuration, such as global, that belongs to no machine
  So that I can keep one standard setup and apply it to any machine

  A configuration is a configuration document under a name, versioned like an agent (ADR 0004, protostar-cli#214): every
  push names the version it was edited from, a push from an older one is refused, and a rename or delete leaves a
  tombstone. It starts as a copy of a machine's snapshot or as a document a person or an agent wrote.

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in

  Scenario: A configuration copied from a snapshot keeps the copy when the machine changes
    Given alice pushes her laptop's snapshot with model "opus"
    When alice creates the configuration "global" from her laptop's snapshot
    Then the configuration push answers "created" at version 1
    And alice's configuration "global" at version 1 has model "opus" and its hook script
    And alice's configuration "global" says it was copied from version 1 of her laptop
    When alice pushes her laptop's snapshot with model "sonnet"
    Then alice's configuration "global" has model "opus" at version 1

  Scenario: A configuration is versioned like an agent
    Given alice has created the configuration "global" with model "opus"
    When alice pushes "global" with model "sonnet" based on version 1
    Then the configuration push answers "created" at version 2
    When alice pushes "global" with model "sonnet" based on version 1
    Then the configuration push answers "unchanged" at version 2
    When alice pushes "global" with model "haiku" based on version 1
    Then the configuration push is refused as stale at version 2
    When alice pushes "global" with model "haiku" based on version 0
    Then the configuration push is refused as stale at version 2
    And alice's configuration "global" has model "sonnet" at version 2

  Scenario: A push without a base version is refused
    When alice pushes "global" with model "opus" and no base version
    Then the configuration push is refused as invalid

  Scenario: No secret value is stored in a configuration
    When alice creates the configuration "global" from a document with an env value "vim" and a header "Basic abc123"
    Then the configuration push is refused as a configuration secret naming "settings/env/EDITOR" and "mcp/github/headers/Authorization"
    And the configuration refusal does not hold "vim" or "Basic abc123"
    When alice creates the configuration "global" from a document with those values held back
    Then the configuration push answers "created" at version 1
    And no configuration row holds "vim" or "Basic abc123"

  Scenario: Rename and delete leave tombstones that refuse an edit begun before them
    Given alice has created the configuration "global" with model "opus"
    When alice renames the configuration "global" to "base"
    Then alice's configurations are "base"
    And alice's removed configurations are "global" renamed to "base" at version 1
    When alice pushes "global" with model "sonnet" based on version 1
    Then the configuration push is refused as renamed to "base" at version 1
    When alice deletes the configuration "base"
    Then alice has no configurations
    And alice's removed configurations are "base" deleted at version 1, "global" deleted at version 1
    When alice pushes "base" with model "sonnet" based on version 1
    Then the configuration push is refused as deleted at version 1
    When alice pushes "base" with model "haiku" based on version 0
    Then the configuration push answers "created" at version 2

  Scenario: A configuration is compared with a machine, either way round
    Given alice pushes her laptop's snapshot with model "opus"
    And alice has created the configuration "global" with model "sonnet"
    When alice diffs her laptop with the configuration "global"
    Then the configuration diff lists "settings/model" as "changed" from "opus" to "sonnet"
    And the configuration diff's right side is the configuration "global" at version 1
    When alice diffs the configuration "global" with a document for her laptop with model "sonnet"
    Then the configuration diff lists "settings/model" nowhere

  Scenario: Only my own configurations are found
    Given alice pushes her laptop's snapshot with model "opus"
    And alice has created the configuration "global" with model "opus"
    Then bob has no configurations
    And bob reading alice's configuration "global" is refused as an unknown configuration
    And bob copying alice's laptop snapshot into a configuration is refused as an unknown snapshot
