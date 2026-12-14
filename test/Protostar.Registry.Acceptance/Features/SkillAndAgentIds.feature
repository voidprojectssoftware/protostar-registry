Feature: Every skill and custom agent has its own id
  As a developer whose skills and agents move between names and projects
  I want each skill and agent to have an id that never changes
  So that a tool or an agent can name one without knowing what it is called or which project it is in today

  ADR 0009. The id is the row's key, so a rename and a move to another project (a folder linked or unlinked) keep it. A
  delete removes the row, so its id then finds nothing, and a new skill or agent that takes a removed name is a new row
  with an id of its own: the tombstone that remembers the name never hands its id on. The id routes sit beside the name
  routes (`/v1/skills/{id}`, `/v1/agents/{id}`), which keep working. Owner scoping and the id lookup are whole-stack claims.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario Outline: A <kind>'s id is in every answer, and finds it
    When alice pushes the <kind> "deploy" and notes its id
    Then the list and the download give the <kind> "deploy" that id
    And reading that <kind> id answers "deploy" at version 1 without its content
    And reading that <kind> id with its content answers "deploy" at version 1 with that id

    Examples:
      | kind  |
      | skill |
      | agent |

  Scenario Outline: A rename keeps the <kind>'s id, whether it is named by its name or by its id
    Given alice has pushed the <kind> "deploy" and noted its id
    When alice renames the <kind> "deploy" to "ship" by its name
    Then the rename answers "deploy" to "ship" with that id
    And reading that <kind> id answers "ship"
    When alice renames that <kind> id to "release"
    Then the rename answers "ship" to "release" with that id
    And reading that <kind> id answers "release"

    Examples:
      | kind  |
      | skill |
      | agent |

  Scenario Outline: A project <kind> keeps its id when its folder is linked to another project, and unlinked again
    Given alice has the <kind> "notes-helper" in the project of the folder "/home/alice/notes" and noted its id
    And alice has a repository project for ids
    When alice links the folder "/home/alice/notes" to that repository project
    Then reading that <kind> id answers "notes-helper" in the repository project
    When alice unlinks the folder "/home/alice/notes" again
    Then reading that <kind> id answers "notes-helper" outside the repository project

    Examples:
      | kind  |
      | skill |
      | agent |

  Scenario Outline: A deleted <kind>'s id finds nothing, and a new <kind> that takes the name gets an id of its own
    Given alice has pushed the <kind> "deploy" and noted its id
    Then the delete preview of that <kind> id names "deploy" and that id
    When alice deletes that <kind> id
    Then reading that <kind> id is refused as unknown
    When alice pushes a new <kind> "deploy" from no version
    Then the new <kind> "deploy" has an id other than that id

    Examples:
      | kind  |
      | skill |
      | agent |

  Scenario Outline: Someone else's <kind> id is unknown, and changes nothing
    Given alice has pushed the <kind> "deploy" and noted its id
    And the user "bob" is signed in
    Then bob reading that <kind> id is refused as unknown
    And bob renaming that <kind> id is refused as not found
    And bob deleting that <kind> id is refused as not found
    And reading that <kind> id answers "deploy"

    Examples:
      | kind  |
      | skill |
      | agent |

  Scenario Outline: A <kind> named like an id is still renamed and deleted by its name
    Given alice has pushed a <kind> whose name looks like an id
    When alice renames that <kind> by its name to "plain-name"
    Then alice has the <kind> "plain-name"
    When alice pushes a <kind> whose name looks like an id again
    And alice deletes that <kind> by its name
    Then alice has only the <kind> "plain-name"

    Examples:
      | kind  |
      | skill |
      | agent |
