Feature: An agent manages my skills, agents and memory through MCP
  As a developer
  I want an agent to list, read, create, edit and rename my skills, agents and memory through MCP
  So that it can do what I can do with the CLI without a shell

  Every write goes through the service the CLI's push reaches, so what an agent stores is what the HTTP API then serves,
  and every refusal is the push's. An agent reads only redacted text, so an edit is a list of replacements matched in that
  text and applied to the stored bytes: a secret it only ever saw as a marker survives (ADR 0007, registry#129).

  Background:
    Given a running registry
    And the user "alice" is signed in
    And alice has created the access token "agent"

  Scenario: An agent creates, edits, reads, lists and renames a skill, and the HTTP API serves the same skill
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the skill "deploy-notes" saying "Ship on Fridays."
    Then list_skills lists "deploy-notes" at version 1
    And get_skill "deploy-notes" reads "Ship on Fridays." at version 1
    When the agent edits the skill "deploy-notes" on version 1, replacing "Fridays" with "Tuesdays"
    Then the change is "versioned" at version 2
    And alice's skill "deploy-notes" over HTTP holds "Ship on Tuesdays." at version 2
    When the agent renames the skill "deploy-notes" to "release-notes"
    Then alice's skill "release-notes" over HTTP holds "name: release-notes" at version 3
    And get_skill "deploy-notes" is refused with problem "unknown-skill"

  Scenario: An agent creates, edits, reads, lists and renames a custom agent, and the HTTP API serves the same agent
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the custom agent "reviewer" saying "Review carefully."
    Then list_agents lists "reviewer" at version 1
    When the agent edits the custom agent "reviewer" on version 1, replacing "carefully" with "briefly"
    Then the change is "versioned" at version 2
    And alice's agent "reviewer" over HTTP holds "Review briefly." at version 2
    When the agent renames the custom agent "reviewer" to "critic"
    Then get_agent "critic" reads "Review briefly." at version 3
    And alice's agent "critic" over HTTP holds "name: critic" at version 3
    When the agent edits the custom agent "critic" on version 3, replacing "briefly" with "kindly"
    Then alice's agent "critic" over HTTP holds "Review kindly." at version 4

  Scenario: An agent creates, edits, reads and lists memory, and the HTTP API serves the same file
    Given alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the memory file "notes/deploy.md" in "demo" saying "Deploys go out on Fridays."
    Then the change is "created" at version 1
    And list_memory for "demo" lists "MEMORY.md" and "notes/deploy.md"
    When the agent edits the memory file "notes/deploy.md" in "demo" on version 1, replacing "Fridays" with "Tuesdays"
    Then the change is "versioned" at version 2
    And alice's memory file "notes/deploy.md" over HTTP holds "Deploys go out on Tuesdays." at version 2
    And get_memory for "demo" reads "notes/deploy.md" version 1 saying "Deploys go out on Fridays."

  Scenario: An agent reads and edits a memory file by the id list_memory gives it
    Given alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent notes the id list_memory gives "MEMORY.md" in "demo"
    Then get_memory by that id reads "MEMORY.md" at version 1 with that id
    When the agent edits the memory file by that id on version 1, replacing "deploy" with "release"
    Then the change is "versioned" at version 2
    And the answer carries that id
    And alice's memory file "MEMORY.md" over HTTP holds "remember the release key rotation" at version 2
    When the agent reads memory by that id and the project "demo" together
    Then the call is refused with problem "invalid-argument"

  Scenario: An agent reads, edits and renames a skill by the id list_skills gives it, and the rename keeps the id
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the skill "deploy-notes" saying "Ship on Fridays."
    Then the answer carries an id
    And list_skills gives "deploy-notes" that id
    And get_skill by that id reads "deploy-notes" at version 1 with that id
    When the agent edits the skill by that id on version 1, replacing "Fridays" with "Tuesdays"
    Then the change is "versioned" at version 2
    And the answer carries that id
    When the agent renames the skill by that id to "release-notes"
    Then the answer carries that id
    And get_skill by that id reads "release-notes" at version 3 with that id
    When the agent reads the skill by that id and the name "release-notes" together
    Then the call is refused with problem "invalid-argument"

  Scenario: An agent reads, edits and renames a custom agent by the id list_agents gives it, and the rename keeps the id
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the custom agent "reviewer" saying "Review carefully."
    Then the answer carries an id
    And list_agents gives "reviewer" that id
    When the agent edits the custom agent by that id on version 1, replacing "carefully" with "briefly"
    Then the change is "versioned" at version 2
    And the answer carries that id
    When the agent renames the custom agent by that id to "critic"
    Then the answer carries that id
    And get_agent by that id reads "critic" at version 3 with that id
    When the agent reads the custom agent by that id and the name "critic" together
    Then the call is refused with problem "invalid-argument"

  Rule: an agent edits without ever seeing a secret

    Scenario: An edit elsewhere keeps a token the agent only saw redacted, and an edit over it is refused
      Given alice has backed up memory "MEMORY.md" in the project "demo" holding a GitHub token
      When alice's agent connects to the MCP endpoint with the token "agent"
      Then get_memory for "demo" shows "[redacted:github-token]" and never the token
      When the agent edits the memory file "MEMORY.md" in "demo" on version 1, replacing "Rotate it monthly." with "Rotate it weekly."
      Then the change is "versioned" at version 2
      And alice's memory file "MEMORY.md" over HTTP holds the token and "Rotate it weekly." at version 2
      And no tool result so far held the token
      When the agent edits the memory file "MEMORY.md" in "demo" on version 2, replacing "token [redacted:github-token]" with "token gone"
      Then the call is refused with problem "edit-touches-redacted"
      And alice's memory file "MEMORY.md" over HTTP holds the token and "Rotate it weekly." at version 2

  Rule: placeholder text is never stored

    Scenario: Text containing a redacted marker is refused, naming the file and line
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent creates the skill "leaky" with a notes.md whose second line is "key [redacted:openai-key]"
      Then the call is refused with problem "redacted-placeholder" naming "notes.md line 2"
      And alice has no skills over HTTP

  Rule: a stale edit is refused as a stale push is

    Scenario: Another machine pushed after the version the agent read
      Given alice has backed up memory "MEMORY.md" in the project "demo" saying "first words"
      And alice's other machine has written "MEMORY.md" in "demo" saying "second words"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent edits the memory file "MEMORY.md" in "demo" on version 1, replacing "first" with "edited"
      Then the call is refused with problem "stale-memory-version"
      When the agent creates the skill "deploy-notes" saying "Ship on Fridays."
      And alice pushes a new version of "deploy-notes" over HTTP
      And the agent edits the skill "deploy-notes" on version 1, replacing "Fridays" with "Tuesdays"
      Then the call is refused with problem "stale-skill-version"

  Scenario: An edit that changes a skill's name is refused and points at rename_skill
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the skill "deploy-notes" saying "Ship on Fridays."
    And the agent edits the skill "deploy-notes" on version 1, replacing "name: deploy-notes" with "name: other"
    Then the call is refused with problem "name-changed" naming "rename_skill"

  Scenario: A create of a name in use is refused
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent creates the skill "deploy-notes" saying "Ship on Fridays."
    And the agent creates the skill "deploy-notes" saying "Again."
    Then the call is refused with problem "skill-name-taken"

  Scenario: A read-only token is refused every write, and nothing changes
    Given alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
    And alice has pushed the skill "deploy-notes" and the agent "reviewer"
    And alice has created the read-only access token "viewer"
    When alice's agent connects to the MCP endpoint with the token "viewer"
    Then every write tool called with real arguments is refused as read-only
    And alice's skills, agents and memory over HTTP are as they were

  Scenario: Another user's skills, agents and memory are not reachable
    Given alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
    And alice has pushed the skill "deploy-notes" and the agent "reviewer"
    And the user "bob" is signed in
    And bob has created the access token "bobs-agent"
    When bob's agent connects to the MCP endpoint with the token "bobs-agent"
    Then list_skills, list_agents and list_memory list nothing
    And get_skill "deploy-notes" is refused with problem "unknown-skill"
    When the agent edits the skill "deploy-notes" on version 1, replacing "a" with "b"
    Then the call is refused with problem "unknown-skill"
    When the agent edits the custom agent "reviewer" on version 1, replacing "a" with "b"
    Then the call is refused with problem "unknown-agent"
    When the agent creates the memory file "x.md" in alice's project saying "hello"
    Then the call is refused with problem "unknown-project"
    And alice's skills, agents and memory over HTTP are as they were
