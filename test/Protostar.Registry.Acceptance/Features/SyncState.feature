Feature: The registry says how a local copy of a skill or agent stands against it
  As a developer whose CLI or agent keeps copies of my skills and agents on several machines
  I want the registry to say, for many copies at once, whether each is current, behind, changed, removed or moved
  So that every client decides it the same way and none keeps its own copy of the rules

  A copy is described by what the client's records say (kind, name, project, the version it last synced) and its content
  hash as the registry computes it (registry#132, ADR 0007). The registry answers from its own versions and tombstones.
  Content is named by a label: the file `---\nname: <name>\ndescription: d\n---\n<label>\n`.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario Outline: A copy compared with a live <kind>
    Given alice has pushed the <kind> "tidy" with content "A" based on version 0
    And alice has pushed the <kind> "tidy" with content "B" based on version 1
    When alice asks the sync state of the <kind> "tidy" synced at version <base> with content "<content>"
    Then the answer's state is "<state>"
    And the answer's current version is 2

    Examples:
      | kind  | base | content | state           |
      | skill | 2    | B       | upToDate        |
      | skill | 1    | A       | updateAvailable |
      | skill | 2    | E       | edited          |
      | skill | 1    | E       | stale           |
      | skill | 0    | E       | edited          |
      | agent | 2    | B       | upToDate        |
      | agent | 1    | A       | updateAvailable |
      | agent | 2    | E       | edited          |
      | agent | 1    | E       | stale           |

  Scenario: A copy of a renamed agent installed under its new name is up to date
    Given alice has pushed the agent "reviewer" with content "A" based on version 0
    And alice has renamed the agent "reviewer" to "critic"
    When alice asks the sync state of the agent "critic" synced at version 1 with content "A" named "critic"
    Then the answer's state is "upToDate"
    And the answer says the copy is not edited

  Scenario Outline: A copy of a <kind> deleted or renamed since it synced is removed
    Given alice has pushed the <kind> "tidy" with content "A" based on version 0
    And alice has pushed the <kind> "tidy" with content "B" based on version 1
    And alice has <removal>
    When alice asks the sync state of the <kind> "tidy" synced at version 1 with content "A"
    Then the answer's state is "removed"
    And the answer's last version is 2
    And the answer's renamed-to is "<renamedTo>"
    And the answer says the copy is not edited

    Examples:
      | kind  | removal                                | renamedTo |
      | skill | deleted the skill "tidy"               |           |
      | skill | renamed the skill "tidy" to "neat"     | neat      |
      | agent | deleted the agent "tidy"               |           |
      | agent | renamed the agent "tidy" to "neat"     | neat      |

  Scenario: A copy synced from a removed skill whose name a new skill took is replaced
    Given alice has pushed the skill "tidy" with content "A" based on version 0
    And alice has pushed the skill "tidy" with content "B" based on version 1
    And alice has deleted the skill "tidy"
    And alice has pushed the skill "tidy" with content "C" based on version 0
    When alice asks the sync state of the skill "tidy" synced at version 2 with content "B"
    Then the answer's state is "replaced"
    And the answer's last version is 2
    And the answer's current version is 3

  Scenario: A copy that never synced but is a removed version is recognised by its content
    Given alice has pushed the agent "tidy" with content "A" based on version 0
    And alice has pushed the agent "tidy" with content "B" based on version 1
    And alice has deleted the agent "tidy"
    When alice asks the sync state of the agent "tidy" synced at version 0 with content "A"
    Then the answer's state is "copyOfRemoved"
    And the answer's copy-of version is 1

  Scenario: A name the registry never had is not in the registry
    When alice asks the sync state of the skill "fresh" synced at version 0 with content "A"
    Then the answer's state is "notInRegistry"

  Scenario: A project copy whose agent a link moved is followed to the other project
    Given alice has pushed the agent "notes-helper" with content "A" in the project of the folder "/home/alice/notes"
    And alice has a repository project that already has a skill named "unrelated"
    When alice links the folder "/home/alice/notes" to the repository project
    And alice asks the sync state of the agent "notes-helper" in the folder's first project synced at version 1 with content "A"
    Then the answer's state is "movedToProject"
    And the answer's moved-to project is the project of the skill "unrelated"

  Scenario Outline: A project copy left in a folder now in another project
    Given alice has pushed the skill "tidy" with content "A" in the project of the folder "/home/alice/notes"
    And alice has pushed the skill "<repository skill>" with content "R" in the project of the folder "/home/alice/other"
    When alice asks the sync state of the skill "tidy" in the folder's first project synced at version 1 with content "<content>" from a folder in the project of the skill "<repository skill>"
    Then the answer's left-behind fate is "<fate>"

    Examples:
      | repository skill | content | fate         |
      | unrelated        | A       | stillLinked  |
      | Tidy             | A       | folderHasOwn |
      | unrelated        | E       | changedHere  |

  Scenario: Many copies of both kinds are answered in one request, in the order asked
    Given alice has pushed the skill "tidy" with content "A" based on version 0
    And alice has pushed the agent "tidy" with content "A" based on version 0
    When alice asks the sync state of these copies
      | kind  | name  | base | content |
      | agent | tidy  | 1    | E       |
      | skill | tidy  | 1    | A       |
      | skill | fresh | 0    | A       |
    Then the answers are, in order
      | kind  | name  | state         |
      | agent | tidy  | edited        |
      | skill | tidy  | upToDate      |
      | skill | fresh | notInRegistry |

  Scenario: Another user's items are never consulted
    Given the user "bob" is signed in
    And bob has pushed the skill "secret" with content "A" in the project of the folder "/home/bob/private"
    When alice asks the sync state of bob's skill "secret" in his project synced at version 1 with content "A"
    Then the answer's state is "notInRegistry"
    And the answer names no current item

  Scenario: A malformed request is refused
    When alice asks the sync state of a copy with no content hash
    Then the sync state request is refused with 400
