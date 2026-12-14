Feature: Every transcript and machine snapshot has its own id
  As a developer whose sessions and setups are backed up from several machines
  I want each transcript and snapshot to have an id the registry gives it
  So that a tool or an agent can name one without its harness, key, machine or project

  ADR 0009. The id is the row's key. A transcript's is not the harness's key: it is the registry's, and a registration
  of the same key from another machine, or a move of its folder to another project, keeps it. A snapshot's is not its
  machine's. The id routes (`/v1/transcripts/{id}`, `/v1/snapshots/{id}`) sit beside the older routes, which keep working.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario: A session's id is in every answer, and every id route finds it
    When alice backs up a session and notes the id its registration gives
    Then the list, a lookup, the detail and the append give the session that id
    And the id routes read the session, its content, its skills and its agents

  Scenario: A session keeps its id when another machine registers it, and when its folder moves to another project
    Given alice has backed up a session from the folder "/home/alice/notes" and noted its id
    And alice has a repository project for sessions
    When alice links the folder "/home/alice/notes" to the repository project for sessions
    Then reading the session by its id names the repository project
    When alice's other machine registers the same session
    Then reading the session by its id names alice's other machine

  Scenario: Deleting a session by its id deletes it, and a subagent's id is refused
    Given alice has backed up a session with a subagent and noted both ids
    Then the delete preview of the session by its id names its key, that id and 1 subagent
    When alice deletes the subagent by its id
    Then the delete is refused with 400
    When alice deletes the session by its id
    Then the delete answers 204
    And reading the session by its id is refused as an unknown transcript
    And a lookup answers the session deleted

  Scenario: Someone else's session id is unknown
    Given alice has backed up a session and noted its id
    And the user "bob" is signed in
    Then bob reading the session by its id is refused as an unknown transcript
    And bob deleting the session by its id is refused as an unknown transcript

  Scenario: A snapshot's id is in every answer, finds it, and is not its machine's
    When alice pushes her machine's snapshot and notes its id
    Then the list and the read give the snapshot that id, which is not the machine's
    And reading the snapshot by its id answers version 1, and with its content the document
    When alice deletes the snapshot by its id
    Then reading the snapshot by its id is refused as an unknown snapshot
    When alice pushes her machine's snapshot again
    Then the new snapshot has an id other than that id

  Scenario: A snapshot is still deleted by its machine's id, as before snapshots had ids
    Given alice has pushed her machine's snapshot and noted its id
    When alice deletes the snapshot by her machine's id
    Then the delete answers 204
    And reading the snapshot by its id is refused as an unknown snapshot
