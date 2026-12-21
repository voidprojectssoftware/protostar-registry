@sign-in-key
Feature: Signing in to the MCP endpoint with the browser
  As a developer
  I want to add my registry to an MCP client such as Claude Code and sign in with the browser
  So that I do not have to make and paste a token for each machine

  The registry is the authorization server and /mcp the protected resource, as the MCP authorization specification
  (2026-07-28) has it (ADR 0007, registry#128). A client is told where to sign in by the 401, signs in with the seeded
  public client protostar-mcp (PKCE, loopback redirect), and sends resource=<registry>/mcp, which becomes its token's
  audience. Only such a token, or a registry access token, is accepted at /mcp, and a token for /mcp is accepted nowhere
  else. Reading is the default scope; a write asks the client to step up to registry.

  Rule: the endpoint tells a client how to sign in

    Scenario: A request without a token is told where to sign in and what to ask for
      Given a running registry
      When a client calls the MCP endpoint without a token
      Then it is answered 401 with a challenge naming the protected resource metadata and the scope "registry:read"
      And the protected resource metadata names the MCP endpoint as the resource and the registry as its authorization server
      And the authorization server metadata, at both well-known paths, offers PKCE with S256 and the scopes "registry, registry:read"

  Rule: an MCP client signs in through the browser

    Scenario: The SDK's own OAuth client signs in as protostar-mcp and lists the tools
      Given a running registry
      When "alice" adds the MCP endpoint to her client with no token and signs in with the browser
      Then the agent sees the tools "search, get_session, get_memory, create_memory" among others
      And the client's token was issued for the MCP endpoint with the scope "registry:read"

    Scenario: The signed-in client reads only its own user's history
      Given a running registry
      And the user "alice" is signed in
      And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
      When "bob" adds the MCP endpoint to his client with no token and signs in with the browser
      Then search for "deploy" finds nothing
      When "alice" adds the MCP endpoint to her client with no token and signs in with the browser
      Then get_memory for "demo" reads "MEMORY.md" with its content

  Rule: only tokens issued for /mcp are accepted there, and nowhere else

    Scenario: A CLI sign-in is refused at /mcp and still works on the HTTP API
      Given a running registry
      And the user "alice" is signed in
      Then a request to the MCP endpoint with alice's signed-in client token is answered 401 with error "invalid_token"
      And alice's signed-in client token still lists her clusters on the HTTP API

    Scenario: A token issued for /mcp is refused by the HTTP API
      Given a running registry
      When "alice" adds the MCP endpoint to her client with no token and signs in with the browser
      Then the client's token is answered 401 by the HTTP API

    Scenario: A sign-in for any other resource is refused
      Given a running registry
      Then a browser sign-in for protostar-mcp with resource "https://elsewhere.example/mcp" is refused with "invalid_target"

  Rule: a write asks for more scope

    Scenario: A read-only sign-in calling a write tool is asked for registry, and a read-write one is let in
      Given a running registry with a write tool that counts its calls
      And "alice" has signed in to the MCP endpoint for protostar-mcp with the scope "registry:read"
      When the sign-in calls the write tool
      Then it is answered 403 with error "insufficient_scope" and scope "registry"
      And the write tool has run 0 times
      When the sign-in calls the read tool "list_sessions"
      Then the call is answered 200
      Given "alice" has signed in to the MCP endpoint for protostar-mcp with the scope "registry"
      When the sign-in calls the write tool
      Then the call is answered 200
      And the write tool has run 1 time

    # The machine a write is attributed to: a sign-in has no machine of its own, so its client stands in for one, as an
    # access token's name does (ADR 0006). One per user and client, registered at sign-in; none for a read-only sign-in.
    Scenario: A read-write sign-in writes memory as a machine named after its client
      Given a running registry
      And the user "alice" is signed in
      And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
      And "alice" has signed in to the MCP endpoint for protostar-mcp with the scope "registry"
      When the sign-in creates the memory file "notes/deploy.md" in "demo" saying "rotate keys on Fridays"
      Then the call is answered 200
      And alice's machines include one named "protostar-mcp"
      And version 1 of "notes/deploy.md" in "demo" was written by the machine "protostar-mcp"
      Given "alice" has signed in to the MCP endpoint for protostar-mcp with the scope "registry"
      Then alice still has one machine named "protostar-mcp"

    # The protostar CLI's proxy (protostar mcp) signs in with the browser too, but it has a machine of its own: it names it in
    # the Protostar-Machine header, as its HTTP API calls name it in their body, and its writes are that machine's (registry#206).
    # A connector without a machine (claude.ai) sends none and keeps writing as its client.
    Scenario: The CLI's sign-in names its machine, and its writes are that machine's
      Given a running registry
      And the user "alice" is signed in
      And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
      And "alice" has signed in to the MCP endpoint for protostar-cli with the scope "registry"
      When the sign-in, naming alice's machine "alice-laptop", creates the memory file "notes/deploy.md" in "demo" saying "rotate keys on Fridays"
      Then the call is answered 200
      And version 1 of "notes/deploy.md" in "demo" was written by the machine "alice-laptop"
      And version 1 of "notes/deploy.md" in "demo" records the machine "alice-laptop" in its provenance

    # An older CLI sends no Protostar-Machine header, so the CLI's sign-in keeps its machine, registered at sign-in. While
    # nothing was written as it, it is not listed: the computer it signed in from is (registry#220). Once something was, it
    # is, so the version's machine can be found. A third-party client's machine is a connected app and is always listed.
    Scenario: A sign-in that names no machine writes as its client, as before
      Given a running registry
      And the user "alice" is signed in
      And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
      And "alice" has signed in to the MCP endpoint for protostar-cli with the scope "registry"
      Then alice has no machine named "protostar-cli"
      When the sign-in creates the memory file "notes/deploy.md" in "demo" saying "rotate keys on Fridays"
      Then the call is answered 200
      And alice's machines include one named "protostar-cli"
      And version 1 of "notes/deploy.md" in "demo" was written by the machine "protostar-cli"

    Scenario: After setup, the CLI's own sign-in is not listed as another machine
      Given a running registry
      And the user "alice" is signed in
      And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
      And "alice" has signed in to the MCP endpoint for protostar-cli with the scope "registry"
      Then alice has 1 machine, named "alice-laptop"
      And list_machines for the sign-in lists 1 machine, named "alice-laptop"

    Scenario: A third-party client's sign-in is listed even before it writes anything
      Given a running registry
      And the user "alice" is signed in
      And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
      And "alice" has signed in to the MCP endpoint for protostar-mcp with the scope "registry"
      Then alice's machines include one named "protostar-mcp"
      And alice has 2 machines

    Scenario: A sign-in naming a machine that is not one of its user's is refused and writes nothing
      Given a running registry
      And the user "alice" is signed in
      And the user "bob" is signed in
      And bob has backed up memory "MEMORY.md" in the project "other" saying "his own notes"
      And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
      And "alice" has signed in to the MCP endpoint for protostar-cli with the scope "registry"
      When the sign-in, naming bob's machine "bob-laptop", creates the memory file "notes/deploy.md" in "demo" saying "rotate keys on Fridays"
      Then it is answered 400 with problem "unknown-machine"
      And alice's memory in "demo" has no file "notes/deploy.md"

    Scenario: An access token writes as its own machine over /mcp
      Given a running registry
      And the user "alice" is signed in
      And alice has backed up memory "MEMORY.md" in the project "demo" saying "remember the deploy key rotation"
      And alice has created the access token "ci"
      When the access token "ci" creates the memory file "notes/deploy.md" in "demo" saying "rotate keys on Fridays"
      Then the call is answered 200
      And version 1 of "notes/deploy.md" in "demo" was written by the machine of the access token "ci"

    Scenario: A read-only sign-in registers no machine
      Given a running registry
      And the user "alice" is signed in
      And "alice" has signed in to the MCP endpoint for protostar-mcp with the scope "registry:read"
      Then alice has no machine named "protostar-mcp"

    Scenario: A read-only access token calling a write tool is refused as a tool result, since it cannot step up
      Given a running registry with a write tool that counts its calls
      And the user "alice" is signed in
      And alice has created the read-only access token "viewer"
      When the access token "viewer" calls the write tool over HTTP
      Then the call is answered 200
      And the write tool has run 0 times
