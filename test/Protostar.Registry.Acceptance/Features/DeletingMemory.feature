Feature: Deleting a memory note keeps its history unless I ask for it all to go
  As a developer who keeps agent memory on several machines
  I want to delete a note for every machine, and to erase every version of one that holds a secret
  So that no pull, search or machine brings back a note I deleted, and an erased secret is gone from the registry

  memory delete keeps the versions (owner's answer to CLI ADR 0002 question 2), and memory delete --all-versions erases
  them. Neither touches a machine's file. The marker has to survive a machine that sends the old file again, with or
  without a record of having synced it, and an erase has to leave nothing of the content in Postgres, search included,
  which is why this is a whole-stack claim.

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in
    And alice's laptop has backed up "port.md" reading "port 1234 zanzibar", then "port 5678 zanzibar"

  Scenario: A delete keeps every version readable, but no pull or search offers the file
    When alice deletes "port.md"
    Then the delete answers "deleted" with 2 versions
    And downloading her memory serves "port.md" at version 2 as deleted everywhere
    And version 1 of "port.md" still reads "port 1234 zanzibar"
    And searching alice's memory for "zanzibar" finds nothing

  Scenario: Sending the old file again, with or without a record of it, does not bring a deleted file back
    Given alice has deleted "port.md"
    When her laptop sends "port.md" reading "port 5678 zanzibar" again, from version 2
    And a machine of hers with no record of the file sends "port.md" reading "port 1234 zanzibar"
    Then downloading her memory serves "port.md" at version 2 as deleted everywhere

  Scenario: New content brings a deleted file back
    Given alice has deleted "port.md"
    When her laptop sends "port.md" reading "port 9999 zanzibar" again, from version 2
    Then downloading her memory serves "port.md" at version 3, present

  Scenario: Erasing every version leaves nothing of the content in the registry
    Given alice's laptop has backed up "secret.md" reading "token ghp_abcdefghijklmnopqrstuvwxyz0123456789 aardvark", then "token ghp_abcdefghijklmnopqrstuvwxyz0123456789 aardvark again"
    When alice erases every version of "secret.md"
    Then the delete answers "erased" with 2 versions
    And no row of the database holds "ghp_abcdefghijklmnopqrstuvwxyz0123456789" or "aardvark"
    And searching alice's memory for "aardvark" finds nothing
    And reading version 1 of "secret.md" is refused as an unknown file
    And downloading her memory does not serve "secret.md"

  Scenario: An erased file is never uploaded again, and starts again only when created
    Given alice's laptop has backed up "secret.md" reading "token ghp_abcdefghijklmnopqrstuvwxyz0123456789", then "token ghp_abcdefghijklmnopqrstuvwxyz0123456789 v2"
    And alice has erased every version of "secret.md"
    When a machine of hers with no record of the file sends "secret.md" reading "token ghp_abcdefghijklmnopqrstuvwxyz0123456789"
    Then the push answers "erased" for "secret.md"
    When alice creates "secret.md" again, reading "rotated"
    Then the create is stored as version 3
    When a machine of hers with no record of the file sends "secret.md" reading "token ghp_abcdefghijklmnopqrstuvwxyz0123456789"
    Then the push answers "erased" for "secret.md"
    And no row of the database holds "ghp_abcdefghijklmnopqrstuvwxyz0123456789"

  Scenario: No one deletes another user's memory
    When bob deletes alice's "port.md"
    Then bob's delete is refused as an unknown project
    And downloading her memory serves "port.md" at version 2, present
