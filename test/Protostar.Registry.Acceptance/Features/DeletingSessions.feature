@object-store
Feature: A session can be deleted for good
  As a developer who backed up a session holding something that should not be kept
  I want to delete it from the registry, with everything made from it
  So that no copy is left to read, search or restore, and no machine of mine sends it back

  Owner decision on protostar-cli#166 (CLI ADR 0002, question 1). Deleting removes the session, its subagents, their
  search entries and their stored content. The registry keeps only the session's key, so every way a client sends a
  session it does not find again (registering it, appending to it, a lookup before re-sending) is told it was deleted.

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in
    And alice has backed up a session about "andromeda" that she keeps
    And alice has backed up a session about "nebula" with a subagent

  Scenario: Deleting a session removes it, its subagents, its search entries and its stored content
    When alice deletes the "nebula" session
    Then the delete is answered 204
    And alice's session list holds only the "andromeda" session
    And alice's subagent list is empty
    And reading the "nebula" session is refused with 404
    And alice's search for "nebula" finds nothing
    And the object store holds only the "andromeda" session's content
    And alice can still read the "andromeda" session

  Scenario: A deleted session is not taken again from any client
    Given alice has deleted the "nebula" session
    Then registering the "nebula" session again is refused as deleted
    And registering a subagent of the "nebula" session is refused as deleted
    And appending to the "nebula" session is refused as deleted
    And looking up the "nebula" session and its subagent answers both deleted
    And looking up the "andromeda" session answers it known and not deleted
    And alice's session list holds only the "andromeda" session

  Scenario: A subagent is deleted only with its session
    When alice deletes the subagent of the "nebula" session
    Then the delete is answered 400
    And alice can still read the "nebula" session

  Scenario: Another user's session cannot be deleted
    When bob deletes alice's "nebula" session
    Then the delete is answered 404
    And alice can still read the "nebula" session

  Scenario: A session deleted twice is not found the second time
    Given alice has deleted the "nebula" session
    When alice deletes the "nebula" session
    Then the delete is answered 404
