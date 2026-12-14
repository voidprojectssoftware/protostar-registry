Feature: An agent reads every machine's setup and publishes a configuration through MCP
  As a developer with several machines
  I want an agent to read every machine's configuration and publish a standard one through MCP
  So that "what should be the same everywhere?" ends in a configuration I can add to a cluster

  The configuration tools (registry#131, ADR 0007) call the services the HTTP API calls: one diff for the CLI and the agent,
  and a configuration an agent writes is checked as any push is. Nothing here touches a machine. Each scenario drives /mcp
  with the MCP SDK's own client and reads the result back over HTTP.

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in
    And alice's linux laptop has pushed a snapshot with model "opus"
    And alice's windows desktop has pushed a snapshot with model "sonnet", a changed hook script and an MCP server at "C:\tools\db.exe"
    And alice has created the access token "agent"

  Scenario: An agent reads two machines' setups and compares them with the registry's one diff
    When alice's agent connects to the MCP endpoint with the token "agent"
    Then list_config lists the snapshots of "alice-laptop" and "alice-desktop"
    And get_config for the machine "alice-laptop" is the redacted document the HTTP API serves
    And diff_config of "alice-laptop" and "alice-desktop" is the HTTP API's diff of the two machines

  Scenario: An agent publishes global, edits it, renames it and deletes it
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the configuration "global" from a written document with model "opus"
    Then the tool answers "created" at version 1
    And get_config for the configuration "global" is the redacted document the HTTP API serves
    When the agent edits "global" based on version 1, replacing '"value":"opus"' with '"value":"fable"'
    Then the tool answers "created" at version 2
    And alice's configuration "global" has model "fable" at version 2
    When the agent edits "global" based on version 1, replacing '"value":"fable"' with '"value":"haiku"'
    Then the tool is refused with "stale-configuration-version" and currentVersion 2
    And alice's configuration "global" has model "fable" at version 2
    When the agent diffs the machine "alice-laptop" with the configuration "global"
    Then the tool's diff lists "settings/model" as "changed"
    When the agent renames the configuration "global" to "base"
    Then alice's configurations are "base"
    When the agent edits "global" based on version 2, replacing '"value":"fable"' with '"value":"haiku"'
    Then the tool is refused with "configuration-renamed"
    When the agent previews deleting the configuration "base"
    Then the preview says 2 versions go and confirm is "base"
    When the agent deletes the configuration "base" confirming "bas"
    Then the tool is refused with "delete-not-confirmed"
    And alice's configurations are "base"
    When the agent deletes the configuration "base" confirming "base"
    Then the configuration tool answers deleted
    And alice has no configurations

  Scenario: A configuration holding a value that is never stored is refused, with nothing stored
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the configuration "global" from a written document with an env value "vim"
    Then the tool is refused with "configuration-secret"
    And alice has no configurations
    When the agent creates the configuration "global" from a written document with the env value held back
    Then the tool answers "created" at version 1
    When the agent edits "global" based on version 1, replacing '"heldBack":true' with '"value":"vim"'
    Then the tool is refused with "configuration-secret"
    When the agent edits "global" based on version 1, replacing '"value":"opus"' with '"value":"[redacted:github-token]"'
    Then the tool is refused with "redacted-placeholder"
    And alice's configuration "global" has model "opus" at version 1
    And no configuration row holds "vim", though it holds the name EDITOR

  Scenario: A machine's snapshot is deleted only when confirm is its whole id
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent previews deleting the snapshot of "alice-desktop"
    Then the preview's confirm is the desktop's id
    When the agent deletes the snapshot of "alice-desktop" confirming "alice-desktop"
    Then the tool is refused with "delete-not-confirmed"
    When the agent deletes the snapshot of "alice-desktop" confirming its whole id
    Then the configuration tool answers deleted
    And list_config lists the snapshots of "alice-laptop"

  Scenario: Another user's setups and configurations are not reachable
    Given alice has created the configuration "global" with model "opus"
    And bob has created the access token "bobs-agent"
    When bob's agent connects to the MCP endpoint with the token "bobs-agent"
    Then list_config lists no snapshots and no configurations
    And get_config for the configuration "global" is refused with "unknown-configuration"
    And get_config for the machine "alice-laptop" is refused with "unknown-snapshot"
    And get_config for alice's laptop by id is refused with "unknown-snapshot"
    When the agent edits "global" based on version 1, replacing '"value":"opus"' with '"value":"haiku"'
    Then the tool is refused with "unknown-configuration"
    When the agent deletes the configuration "global" confirming "global"
    Then the tool is refused with "unknown-configuration"
    And alice's configurations are "global"
