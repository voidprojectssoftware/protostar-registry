Feature: The registry owns a rename's name line, what a name means, and what a new item starts from
  As a developer with skills and agents on several machines and in claude.ai
  I want the registry to decide these the same way for every client
  So that the CLI and an agent over MCP never disagree, and no client has to finish the registry's work

  registry#181 (ADR 0007: rules live in the registry, the CLI keeps harness translation). Each is asked for, so a client from
  before it reads the answers it always read: a rename sets the item's name: line only with rewriteName (capability
  rename-rewrites-name), the lookup and the templates are new routes (name-lookup, create-templates). The MCP tools always
  rename this way, refuse with the same candidates, and serve the same templates.

  Background:
    Given a running registry
    And the user "alice" is signed in
    And alice has created the access token "agent"

  Rule: a rename asked to rewrite the name stores the new name line with it, in one step

    Scenario Outline: A <kind> renamed with rewriteName says its new name in its next version
      Given alice has pushed a <kind> named "old-name"
      When alice renames the <kind> "old-name" to "new-name" over HTTP, asking to rewrite the name
      Then the rename answers version 2 with the name rewritten
      And alice's <kind> "new-name" at version 2 says "name: new-name"
      And alice's <kind> "new-name" at version 1 says "name: old-name"

      Examples:
        | kind  |
        | skill |
        | agent |

    Scenario Outline: A <kind> renamed without asking answers exactly as before and stores no version
      Given alice has pushed a <kind> named "old-name"
      When alice renames the <kind> "old-name" to "new-name" over HTTP
      Then the rename answers exactly "oldName, name, projectId, id"
      And alice's <kind> "new-name" at version 1 says "name: old-name"
      And alice's <kind> "new-name" has no version 2

      Examples:
        | kind  |
        | skill |
        | agent |

    Scenario Outline: Asking again on a <kind> an older client renamed sets the name line it left behind
      Given alice has pushed a <kind> named "old-name"
      And alice has renamed the <kind> "old-name" to "new-name" over HTTP
      When alice renames the <kind> "new-name" to "new-name" over HTTP, asking to rewrite the name
      Then the rename answers version 2 with the name rewritten
      And alice's <kind> "new-name" at version 2 says "name: new-name"

      Examples:
        | kind  |
        | skill |
        | agent |

    Scenario Outline: An agent renames a <kind> over MCP and it says its new name in one step
      Given alice has pushed a <kind> named "old-name"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent renames the <kind> "old-name" to "new-name" through the tool
      Then the rename tool answers "renamed" at version 2
      And alice's <kind> "new-name" at version 2 says "name: new-name"

      Examples:
        | kind  |
        | skill |
        | agent |

  Rule: a name in more than one scope is refused with its candidates, in one shape over HTTP and MCP

    Scenario Outline: A <kind> name that is both unscoped and a project's is refused, never picked
      Given alice has pushed a <kind> named "tidy"
      And alice has pushed a <kind> named "tidy" in the project "widget"
      When alice looks up the <kind> "tidy" over HTTP in the unscoped scope and the project "widget"
      Then the lookup is refused with 409 "ambiguous-<kind>" and both <kind>s as candidates, each with its id
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent reads the <kind> "tidy" by name alone
      Then the tool refuses with "ambiguous-<kind>" and the same candidates as HTTP

      Examples:
        | kind  |
        | skill |
        | agent |

    Scenario Outline: A <kind> lookup finds the one in the scopes asked, and says where else the name is
      Given alice has pushed a <kind> named "tidy" in the project "widget"
      When alice looks up the <kind> "tidy" over HTTP in the unscoped scope and the project "widget"
      Then the lookup finds the <kind> of the project "widget"
      When alice looks up the <kind> "tidy" over HTTP in the unscoped scope
      Then the lookup is refused with 404 "unknown-<kind>" and the <kind> of the project "widget" as the candidate
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent reads the unscoped <kind> "tidy"
      Then the tool refuses with "unknown-<kind>" and the same candidates as HTTP

      Examples:
        | kind  |
        | skill |
        | agent |

  Rule: the registry serves what a new skill or agent starts from

    Scenario Outline: The <kind> template is the same over HTTP and MCP
      When alice asks for the <kind> template for "notes"
      Then the <kind> template is "---\nname: notes\ndescription: \n---\n\n"
      When alice's agent connects to the MCP endpoint with the token "agent"
      Then the tool's <kind> template for "notes" is the same
      And a <kind> template for "a/b" is refused over HTTP and MCP

      Examples:
        | kind  |
        | skill |
        | agent |
