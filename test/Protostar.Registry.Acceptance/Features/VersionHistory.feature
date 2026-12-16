Feature: The versions of a skill or an agent can be listed
  As a developer who curates skills and agents on more than one machine
  I want to see every version of one, when and where it was pushed, and when it was renamed or deleted
  So that I can find an older version to read or compare without guessing its number

  GET /v1/skills/{name}/versions and /v1/agents/{name}/versions list the history newest first (registry#167), one entry per
  version (registry#215). A rename keeps every version, so it is an event on the version current then, read from the old
  names' tombstones; a rename that set the item's own name line stored a version to do it, and that version is the rename.
  A delete removes the versions, so a deleted name's history is what its tombstones kept: numbers and content hashes, no
  time, machine or content, the renames from the tombstones of its old names, and the delete as an event on the last. A
  rename's tombstone records the version it stored, so after a delete that version still reads as the rename (registry#224).
  A history carries the id of the skill or agent it is about (ADR 0009), which a rename keeps and a tombstone remembers.
  An old name of an item renamed and then deleted reads as that item's history, named as it was deleted (registry#226); an
  old name of a live item has no history of its own.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario: A skill's versions are listed newest first with the machine that pushed each
    Given alice has pushed the skill "alpha" from her laptop, then edited it from her laptop
    When alice lists the versions of the skill "alpha"
    Then the history is not deleted and reads
      | change  | version | from | to | machine      | content | events |
      | edited  | 2       |      |    | alice-laptop | yes     |        |
      | created | 1       |      |    | alice-laptop | yes     |        |
    And every version in the history has a push time and a content hash
    And alice can download each listed version of the skill "alpha" by its number

  Scenario: Renames are events on the versions current then, and the history follows the skill to its new name
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has noted the id of the skill "alpha"
    And alice has renamed the skill "alpha" to "beta"
    And alice has pushed a new version of the skill "beta" based on version 2
    And alice has renamed the skill "beta" to "gamma"
    When alice lists the versions of the skill "gamma"
    Then the history is not deleted and reads
      | change  | version | from  | to    | machine | content | events |
      | edited  | 3       |       |       |         | yes     | renamed beta->gamma |
      | edited  | 2       |       |       |         | yes     | renamed alpha->beta |
      | created | 1       |       |       |         | yes     |        |
    And the history names the skill by the id it had

  Scenario: A deleted skill's history is what the registry kept of it
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has noted the id of the skill "alpha"
    And alice has deleted the skill "alpha"
    When alice lists the versions of the skill "alpha"
    Then the history is deleted and reads
      | change  | version | from | to | machine | content | events |
      | edited  | 2       |      |    |         | no      | deleted |
      | created | 1       |      |    |         | no      |        |
    And the history names the skill by the id it had
    And the history says when it was deleted

  Scenario: A skill that reused a deleted name starts its own history
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has deleted the skill "alpha"
    And alice has pushed a new version of the skill "alpha" based on version 0
    When alice lists the versions of the skill "alpha"
    Then the history is not deleted and reads
      | change  | version | from | to | machine | content | events |
      | created | 3       |      |    |         | yes     |        |

  Scenario: A global skill and a project skill of the same name have separate histories
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has pushed the skill "alpha" in the project of a folder
    When alice lists the versions of the skill "alpha" in that project
    Then the history is not deleted and reads
      | change  | version | from | to | machine      | content | events |
      | created | 1       |      |    | alice-laptop | yes     |        |

  Scenario: Only the owner sees a history
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And the user "bob" is signed in
    When bob lists the versions of the skill "alpha"
    Then the history answers 404

  Scenario: A name never used answers 404
    When alice lists the versions of the skill "nothing-here"
    Then the history answers 404

  Scenario: An agent's versions are listed like a skill's
    Given alice has pushed the agent "reviewer" twice, reaching version 2
    And alice has renamed the agent "reviewer" to "critic"
    When alice lists the versions of the agent "critic"
    Then the history is not deleted and reads
      | change  | version | from | to | machine | content | events                 |
      | edited  | 2       |      |    |         | yes     | renamed reviewer->critic |
      | created | 1       |      |    |         | yes     |                        |
    And alice can download each listed version of the agent "critic" by its number

  Scenario: Create, rename and delete of an agent: one entry per version, and the rename that set the name line is that version
    Given alice has created the agent "sofia-reviewer" from her laptop on ubuntu 22.04
    And alice has renamed the agent "sofia-reviewer" to "sofia-sql-reviewer" from her laptop on ubuntu 22.04, setting its name line
    When alice lists the versions of the agent "sofia-sql-reviewer"
    Then the history is not deleted and reads
      | change  | version | from           | to                 | machine      | content | events |
      | renamed | 2       | sofia-reviewer | sofia-sql-reviewer | alice-laptop | yes     |        |
      | created | 1       |                |                    | alice-laptop | yes     |        |
    And every version in the history says it came from ubuntu 22.04
    When alice deletes the agent "sofia-sql-reviewer"
    And alice lists the versions of the agent "sofia-sql-reviewer"
    Then the history is deleted and reads
      | change  | version | from           | to                 | machine | content | events  |
      | renamed | 2       | sofia-reviewer | sofia-sql-reviewer |         | no      | deleted |
      | created | 1       |                |                    |         | no      |         |
    And the history says when it was deleted

  Scenario: A deleted skill's history keeps its renames, each where it happened
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has renamed the skill "alpha" to "beta", setting its name line
    And alice has renamed the skill "beta" to "gamma"
    And alice has deleted the skill "gamma"
    When alice lists the versions of the skill "gamma"
    Then the history is deleted and reads
      | change  | version | from  | to   | machine | content | events                       |
      | renamed | 3       | alpha | beta |         | no      | renamed beta->gamma; deleted |
      | edited  | 2       |       |      |         | no      |                              |
      | created | 1       |       |      |         | no      |                              |

  Scenario: A skill renamed with its name line set reads the same way
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has renamed the skill "alpha" to "beta", setting its name line
    When alice lists the versions of the skill "beta"
    Then the history is not deleted and reads
      | change  | version | from  | to   | machine | content | events |
      | renamed | 3       | alpha | beta |         | yes     |        |
      | edited  | 2       |       |      |         | yes     |        |
      | created | 1       |       |      |         | yes     |        |

  Scenario: A skill renamed and then deleted is one history, asked for by its old name or its last
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has noted the id of the skill "alpha"
    And alice has renamed the skill "alpha" to "beta"
    And alice has deleted the skill "beta"
    When alice lists the versions of the skill "alpha"
    Then the history is named "beta"
    And the history is deleted and reads
      | change  | version | from | to | machine | content | events                       |
      | edited  | 2       |      |    |         | no      | renamed alpha->beta; deleted |
      | created | 1       |      |    |         | no      |                              |
    And the history names the skill by the id it had
    And the history says when it was deleted
    When alice lists the versions of the skill "beta"
    Then the history is named "beta"
    And the history is deleted and reads
      | change  | version | from | to | machine | content | events                       |
      | edited  | 2       |      |    |         | no      | renamed alpha->beta; deleted |
      | created | 1       |      |    |         | no      |                              |
    And the history names the skill by the id it had

  Scenario: Every old name of a skill renamed twice and then deleted reads as its history
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has renamed the skill "alpha" to "beta", setting its name line
    And alice has renamed the skill "beta" to "gamma"
    And alice has deleted the skill "gamma"
    When alice lists the versions of the skill "beta"
    Then the history is named "gamma"
    And the history is deleted and reads
      | change  | version | from  | to   | machine | content | events                       |
      | renamed | 3       | alpha | beta |         | no      | renamed beta->gamma; deleted |
      | edited  | 2       |       |      |         | no      |                              |
      | created | 1       |       |      |         | no      |                              |

  Scenario: An agent renamed and then deleted is one history, asked for by its old name or its last
    Given alice has pushed the agent "reviewer" twice, reaching version 2
    And alice has renamed the agent "reviewer" to "critic"
    And alice has deleted the agent "critic"
    When alice lists the versions of the agent "reviewer"
    Then the history is named "critic"
    And the history is deleted and reads
      | change  | version | from | to | machine | content | events                            |
      | edited  | 2       |      |    |         | no      | renamed reviewer->critic; deleted |
      | created | 1       |      |    |         | no      |                                   |
    And the history says when it was deleted
    When alice lists the versions of the agent "critic"
    Then the history is named "critic"
    And the history is deleted and reads
      | change  | version | from | to | machine | content | events                            |
      | edited  | 2       |      |    |         | no      | renamed reviewer->critic; deleted |
      | created | 1       |      |    |         | no      |                                   |

  Scenario: A skill renamed and not deleted is listed under its new name only, as before
    Given alice has pushed the skill "alpha" twice, reaching version 2
    And alice has renamed the skill "alpha" to "beta"
    When alice lists the versions of the skill "alpha"
    Then the history answers 404
    When alice lists the versions of the skill "beta"
    Then the history is named "beta"
    And the history is not deleted and reads
      | change  | version | from | to | machine | content | events              |
      | edited  | 2       |      |    |         | yes     | renamed alpha->beta |
      | created | 1       |      |    |         | yes     |                     |

  Scenario: An agent renamed and not deleted is listed under its new name only, as before
    Given alice has pushed the agent "reviewer" twice, reaching version 2
    And alice has renamed the agent "reviewer" to "critic"
    When alice lists the versions of the agent "reviewer"
    Then the history answers 404
    When alice lists the versions of the agent "critic"
    Then the history is named "critic"
    And the history is not deleted and reads
      | change  | version | from | to | machine | content | events                   |
      | edited  | 2       |      |    |         | yes     | renamed reviewer->critic |
      | created | 1       |      |    |         | yes     |                          |
