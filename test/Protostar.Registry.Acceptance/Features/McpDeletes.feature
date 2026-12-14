Feature: An agent deletes one item it names in full, after a preview says what goes
  As a developer
  I want every delete to tell me exactly what it removes, and an agent to delete only what it names in full
  So that "delete the old skill" through an agent removes that one item, and I know what went before it does

  The owner answered ADR 0007 question 2: agents can delete through MCP too. Each delete tool takes one item and a required
  confirm equal to its full name (with its project for a project's item), the memory file's path, or the session's whole key;
  a prefix is refused, as the CLI's --yes with a short id is (CLI ADR 0002). Each has a preview tool that changes nothing,
  and the preview comes from the same service as the HTTP preview the CLI's question reads, so both say the same (registry#134).
  The delete itself is the HTTP delete's, so what it leaves behind (a reserved name, a deleted session's marker, an erased
  file's hashes) is the same.

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in
    And alice has the skill "notes", the agent "reviewer" and the project "demo"
    And alice has created the access token "agent"

  Rule: a preview says what goes and changes nothing, as the HTTP preview does

    Scenario: The preview of a skill names its versions, the clusters it leaves and its reserved name
      Given alice has pushed the skill "notes" again
      And alice has created the cluster "laptop"
      And alice adds "notes" to "laptop"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent previews deleting the skill "notes"
      Then the preview says 2 versions go, it leaves "laptop", and confirm is "notes"
      And the preview is what the HTTP API's preview of the skill "notes" answers
      And alice still has the skill "notes" over HTTP
      And the cluster "laptop" holds "skill:notes"

    Scenario: The preview of a session names its title, project, machine, size and subagents, as the HTTP preview does
      Given alice has backed up a session about "andromeda" with a subagent
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent previews deleting the "andromeda" session by the start of its id
      Then the session preview names its title "Look into the andromeda survey.", its machine, 1 subagent and its size, and confirm is its whole key
      And the preview is what the HTTP API's preview of the "andromeda" session answers
      And alice can still read the "andromeda" session

  Rule: an agent deletes only by naming the item in full

    Scenario: A skill is deleted with its full name; a prefix is refused and nothing changes
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent deletes the skill "notes" confirming "note"
      Then the agent's call is refused with problem "delete-not-confirmed"
      And alice still has the skill "notes" over HTTP
      When the agent deletes the skill "notes" confirming "notes"
      Then the agent answers deleted, with 1 version gone
      And alice has no skill "notes" over HTTP, and lists it as deleted
      And pushing a copy of the skill "notes" over HTTP is refused with problem "skill-deleted"

    Scenario: A skill named by its id is previewed and deleted, still confirmed with its full name
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent previews deleting the skill "notes" by its id
      Then the preview's confirm is "notes"
      And the preview carries the skill "notes"'s id
      When the agent deletes the skill "notes" by its id confirming "note"
      Then the agent's call is refused with problem "delete-not-confirmed"
      When the agent deletes the skill "notes" by its id confirming "notes"
      Then the agent answers deleted, with 1 version gone
      And alice has no skill "notes" over HTTP, and lists it as deleted

    Scenario: A project's skill is confirmed with its project's name
      Given alice's project has the skill "deploy"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent previews deleting the skill "deploy"
      Then the preview's confirm is "demo/deploy"
      When the agent deletes the skill "deploy" confirming "deploy"
      Then the agent's call is refused with problem "delete-not-confirmed"
      When the agent deletes the skill "deploy" confirming "demo/deploy"
      Then the agent answers deleted, with 1 version gone

    Scenario: A custom agent is deleted with its full name, and its name stays reserved
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent deletes the custom agent "reviewer" confirming "reviewer2"
      Then the agent's call is refused with problem "delete-not-confirmed"
      When the agent deletes the custom agent "reviewer" confirming "reviewer"
      Then the agent answers deleted, with 1 version gone
      And pushing a copy of the agent "reviewer" over HTTP is refused with problem "agent-deleted"

    Scenario: A session is deleted with its whole key, never its start, and is refused when uploaded again
      Given alice has backed up a session about "andromeda" with a subagent
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent deletes the "andromeda" session confirming the start of its id
      Then the agent's call is refused with problem "delete-not-confirmed"
      And alice can still read the "andromeda" session
      When the agent deletes the "andromeda" session confirming its whole key
      Then the agent answers deleted, with 1 subagent gone
      And reading the "andromeda" session is refused with 404
      And registering the "andromeda" session again is refused as deleted

    Scenario: A subagent is not deleted on its own
      Given alice has backed up a session about "andromeda" with a subagent
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent deletes the subagent of the "andromeda" session confirming its whole key
      Then the agent's call is refused with problem "invalid-argument"
      And alice can still read the "andromeda" session

    Scenario: A memory file deleted through MCP keeps its versions, as the CLI's delete does
      Given alice's laptop has backed up "notes.md" reading "port 8080", then "port 9090"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent previews deleting the memory file "notes.md"
      Then the memory preview's outcome is "deleted" with 2 versions, and confirm is "notes.md"
      When the agent deletes the memory file "notes.md" confirming "notes.md"
      Then the agent answers deleted, with outcome "deleted"
      And downloading her memory serves "notes.md" at version 2 as deleted everywhere
      And version 1 of "notes.md" still reads "port 8080"

    Scenario: A memory file erased through MCP leaves nothing of its secret, and its content is refused when sent again
      Given alice's laptop has backed up "secret.md" reading "token ghp_abcdefghijklmnopqrstuvwxyz0123456789 aardvark", then "token ghp_abcdefghijklmnopqrstuvwxyz0123456789 aardvark again"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent previews erasing every version of the memory file "secret.md"
      Then the memory preview's outcome is "erased" with 2 versions, and confirm is "secret.md"
      When the agent erases every version of the memory file "secret.md" confirming "secret"
      Then the agent's call is refused with problem "delete-not-confirmed"
      And version 1 of "secret.md" still reads "token ghp_abcdefghijklmnopqrstuvwxyz0123456789 aardvark"
      When the agent erases every version of the memory file "secret.md" confirming "secret.md"
      Then the agent answers deleted, with outcome "erased"
      And no row of the database holds "ghp_abcdefghijklmnopqrstuvwxyz0123456789" or "aardvark"
      And searching alice's memory for "aardvark" finds nothing
      When a machine of hers with no record of the file sends "secret.md" reading "token ghp_abcdefghijklmnopqrstuvwxyz0123456789 aardvark"
      Then the push answers "erased" for "secret.md"

    Scenario: A cluster is deleted with its name, and its members stay
      Given alice has created the cluster "laptop"
      And alice adds "notes, reviewer" to "laptop"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent previews deleting the cluster "laptop"
      Then the cluster preview lists "skill:notes, agent:reviewer" staying, and confirm is "laptop"
      When the agent deletes the cluster "laptop" confirming "lap"
      Then the agent's call is refused with problem "delete-not-confirmed"
      And the cluster "laptop" holds "skill:notes, agent:reviewer"
      When the agent deletes the cluster "laptop" confirming "laptop"
      Then the agent answers deleted
      And alice has no cluster "laptop"
      And alice still has the skill "notes", the agent "reviewer" and the project

  Rule: a read-only token previews but never deletes, and another user's items are out of reach

    Scenario: A read-only token is let preview and refused every delete, and nothing changes
      Given alice has created the read-only access token "viewer"
      When alice's agent connects to the MCP endpoint with the token "viewer"
      And the agent previews deleting the skill "notes"
      Then the preview's confirm is "notes"
      When the agent deletes the skill "notes" confirming "notes"
      Then the agent's call is refused with problem "read-only-access-token"
      And alice still has the skill "notes" over HTTP

    Scenario: Another user's agent cannot preview or delete alice's items
      Given alice has backed up a session about "andromeda" with a subagent
      And bob has created the access token "bobs"
      When bob's agent connects to the MCP endpoint with the token "bobs"
      And the agent previews deleting the skill "notes"
      Then the agent's call is refused with problem "unknown-skill"
      When the agent deletes the skill "notes" confirming "notes"
      Then the agent's call is refused with problem "unknown-skill"
      When the agent deletes the "andromeda" session confirming its whole key
      Then the agent's call is refused with problem "unknown-transcript"
      And alice still has the skill "notes" over HTTP
      And alice can still read the "andromeda" session
