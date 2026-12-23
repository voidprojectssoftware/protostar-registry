Feature: Editing memory from the CLI never loses an edit made elsewhere
  As a developer who edits a memory note from whichever machine I am on
  I want my edit to become the note every machine pulls, and an edit from an old version refused
  So that two machines editing one note at once never silently drop one of the edits

  memory create and memory edit write a file by project id, with no checkout of the project needed. An edit names
  the version it was made from, which must still be current. Two edits from the same version at once race in Postgres,
  on the next version number and on the note's row version (ADR 0023), which is why this is a whole-stack claim.

  Background:
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up the memory note "port.md" reading "port 1234"

  Scenario: An edit is what the next pull downloads, built on the version it was edited from
    When alice edits "port.md" from version 1 to read "port 5678"
    Then the edit is stored as version 2
    And downloading her memory serves "port.md" at version 2 reading "port 5678", based on version 1

  Scenario: Two edits from the same version at once: one is stored, the other is refused as stale
    When alice sends two different edits of "port.md" from version 1 at once
    Then one edit is stored as version 2
    And the other is refused as stale with current version 2

  Rule: whatever moment the other edit is stored at, the edit that read the note before it is refused (registry#341)

    Each of these holds one edit at a point in the database, stores the other edit meanwhile, then lets the first go on.

    Scenario: An edit held after reading the note's row, before its versions, is refused as stale
      When alice's edit of "port.md" from version 1 to read "from the laptop" is held between reading the note and its versions
      And alice's other edit of "port.md" from version 1 to read "from the desktop" is answered meanwhile
      And the held edit goes on
      Then one edit is stored as version 2
      And the other is refused as stale with current version 2
      And the registry logged no errors

    Scenario: An edit held just before it saves is refused as stale
      When alice's edit of "port.md" from version 1 to read "from the laptop" is held just before it saves
      And alice's other edit of "port.md" from version 1 to read "from the desktop" is answered meanwhile
      And the held edit goes on
      Then one edit is stored as version 2
      And the other is refused as stale with current version 2
      And the registry logged no errors

    Scenario: An edit back to an earlier version, held just before it saves, is refused as stale
      Given alice has edited "port.md" from version 1 to read "port 5678"
      When alice's edit of "port.md" from version 2 to read "port 1234" is held just before it saves
      And alice's other edit of "port.md" from version 2 to read "port 9999" is answered meanwhile
      And the held edit goes on
      Then one edit is stored as version 3
      And the other is refused as stale with current version 3
      And downloading her memory serves "port.md" at version 3 reading "port 9999", based on version 2
      And the registry logged no errors

  Scenario: Creating a note that exists is refused
    When alice creates "port.md" reading "port 9999"
    Then the create is refused because the file exists at version 1
