Feature: My agents reach the registry's own MCP endpoint
  As a developer
  I want my agents to reach my registry's MCP endpoint directly
  So that an agent with no Protostar CLI (another machine, a hosted agent) can search and read my history

  The registry serves MCP at /mcp over Streamable HTTP (ADR 0007, registry#127). Its tools call the same application
  services as the HTTP endpoints, in process, and answer with the fields the CLI's local server (protostar mcp) did.
  A failure is a tool result marked isError whose text is the registry's problem. Each scenario drives /mcp with the
  MCP SDK's own client, signed in with a registry access token (ADR 0006).

  Scenario: An access token sees the read tools and the skills, agents, memory, cluster, project and configuration writes
    Given a running registry
    And the user "alice" is signed in
    And alice has created the access token "agent"
    When alice's agent connects to the MCP endpoint with the token "agent"
    Then the agent sees exactly the tools "search, list_sessions, get_session, get_session_skills, get_session_agents, get_memory, get_agent, list_skills, get_skill, get_skill_template, create_skill, edit_skill, rename_skill, list_agents, get_agent_template, create_agent, edit_agent, rename_agent, list_memory, get_memory_template, create_memory, edit_memory, move_memory, list_clusters, get_cluster, get_cluster_coverage, create_cluster, rename_cluster, add_to_cluster, remove_from_cluster, list_projects, rename_project, link_project, unlink_project, list_machines, preview_delete_skill, delete_skill, preview_delete_agent, delete_agent, preview_delete_memory, delete_memory, preview_delete_session, delete_session, preview_delete_cluster, delete_cluster, list_config, get_config, diff_config, create_config, edit_config, rename_config, preview_delete_config, delete_config"

  # The classification of every tool the endpoint serves, as AccessTokens.feature classifies endpoints. A new tool fails
  # this scenario until it is added here: read (marked readOnlyHint, so a read-only token may call it), write, or destructive
  # (a delete, marked destructiveHint; every other tool says destructiveHint: false).
  Scenario: Every tool is classified, and a read-only token is let in by every readable tool
    Given a running registry
    And the user "alice" is signed in
    And alice has created the read-only access token "viewer"
    When alice's agent connects to the MCP endpoint with the token "viewer"
    Then the MCP endpoint serves exactly these tools
      | tool                | class |
      | search              | read  |
      | list_sessions       | read  |
      | get_session         | read  |
      | get_session_skills  | read  |
      | get_session_agents  | read  |
      | get_memory          | read  |
      | get_agent           | read  |
      | list_skills         | read  |
      | get_skill           | read  |
      | get_skill_template  | read  |
      | create_skill        | write |
      | edit_skill          | write |
      | rename_skill        | write |
      | list_agents         | read  |
      | get_agent_template  | read  |
      | create_agent        | write |
      | edit_agent          | write |
      | rename_agent        | write |
      | list_memory         | read  |
      | get_memory_template | read  |
      | create_memory       | write |
      | edit_memory         | write |
      | move_memory         | write |
      | list_clusters       | read  |
      | get_cluster         | read  |
      | get_cluster_coverage | read |
      | create_cluster      | write |
      | rename_cluster      | write |
      | add_to_cluster      | write |
      | remove_from_cluster | write |
      | list_projects       | read  |
      | rename_project      | write |
      | link_project        | write |
      | unlink_project      | write |
      | list_machines       | read  |
      | preview_delete_skill   | read        |
      | delete_skill           | destructive |
      | preview_delete_agent   | read        |
      | delete_agent           | destructive |
      | preview_delete_memory  | read        |
      | delete_memory          | destructive |
      | preview_delete_session | read        |
      | delete_session         | destructive |
      | preview_delete_cluster | read        |
      | delete_cluster         | destructive |
      | list_config            | read        |
      | get_config             | read        |
      | diff_config            | read        |
      | create_config          | write       |
      | edit_config            | write       |
      | rename_config          | write       |
      | preview_delete_config  | read        |
      | delete_config          | destructive |
    And the agent is let in by every "read" tool
    And the agent is refused as read-only by every "write" tool
    And the agent is refused as read-only by every "destructive" tool

  Scenario: A read-only token is refused a tool not marked readable, and nothing changes
    Given a running registry with a write tool that counts its calls
    And the user "alice" is signed in
    And alice has created the read-only access token "viewer"
    And alice has created the access token "agent"
    When alice's agent connects to the MCP endpoint with the token "viewer"
    And the agent calls the write tool
    Then the call is refused as read-only
    And the write tool has run 0 times
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent calls the write tool
    Then the write tool has run 1 time

  Scenario: The tools read my history with the fields the CLI's server returned
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up a session that delegated to her agent "reviewer" and ran a subagent
    And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
    And alice has created the access token "agent"
    When alice's agent connects to the MCP endpoint with the token "agent"
    Then search for "deploy" finds the memory with the fields of the CLI's hits
    And list_sessions lists the session with the fields of the CLI's sessions
    And get_session by the first 8 characters of its id reads the conversation in order
    And get_session by the id list_sessions gave reads the same session
    And get_session with full nests the subagent's conversation after the call that ran it
    And get_session_skills and get_session_agents name the session and what it used
    And get_memory for "demo" reads "MEMORY.md" with its content
    And get_agent "reviewer" reads the agent's file

  Scenario: The start of an id that fits two sessions is refused with the candidates
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up the sessions "abcd1111-0000-0000-0000-000000000001" and "abcd2222-0000-0000-0000-000000000002"
    And alice has created the access token "agent"
    When alice's agent connects to the MCP endpoint with the token "agent"
    Then get_session "abcd" is refused with problem "ambiguous-session" listing 2 candidates
    And get_session "abcd2" reads the session "abcd2222-0000-0000-0000-000000000002"
    And get_session "" is refused with problem "invalid-argument"
    And get_session "nothing-like-it" is refused with problem "unknown-transcript"

  Scenario: A session's id wins over another session's key that is the same
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up a session saying "the first"
    And alice has created the access token "agent"
    When alice's agent connects to the MCP endpoint with the token "agent"
    Then a session whose key is another session's id: get_session by that value reads the session whose id it is, and the other by its own id

  Scenario: A long session comes in pages that cover it exactly once
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up a session of 300 prompts of 1000 characters each
    And alice has created the access token "agent"
    When alice's agent connects to the MCP endpoint with the token "agent"
    And the agent reads the session page by page
    Then it took more than 1 page, each at most 80000 characters
    And the pages hold messages 0 to 299, each once and in order

  Scenario: A list too long for one answer says how many sessions it left out
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up 100 sessions, each starting with a prompt of 2000 characters
    And alice has created the access token "agent"
    When alice's agent connects to the MCP endpoint with the token "agent"
    Then list_sessions with limit 100 answers at most 80000 characters, and its sessions and omitted add up to 100

  Scenario: Another user's history is not reachable
    Given a running registry
    And the users "alice" and "bob" are signed in
    And alice has backed up a session that delegated to her agent "reviewer" and ran a subagent
    And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
    And bob has created the access token "bobs-agent"
    When bob's agent connects to the MCP endpoint with the token "bobs-agent"
    Then search for "deploy" finds nothing
    And list_sessions lists nothing
    And get_session for alice's session is refused with problem "unknown-transcript"
    And get_memory for alice's project is refused with problem "unknown-project"
    And get_agent "reviewer" is refused with problem "unknown-agent"

  Scenario: A request from another origin is refused
    Given a running registry
    And the user "alice" is signed in
    And alice has created the access token "agent"
    Then a request to the MCP endpoint with the token "agent" and the origin "https://evil.example" is answered 403
    And a request to the MCP endpoint without a token and the origin "https://evil.example" is answered 403
    And a request to the MCP endpoint with the token "agent" and the registry's own origin is not refused

  # A browser sign-in is accepted when it was issued for /mcp (McpSignIn.feature); a CLI sign-in is not.
  Scenario: A sign-in not issued for the MCP endpoint is refused, as is no token
    Given a running registry
    And the user "alice" is signed in
    Then a request to the MCP endpoint with alice's signed-in client token is answered 401
    And a request to the MCP endpoint without a token is answered 401
