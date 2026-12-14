Feature: Every memory file has its own id
  As a developer whose agents keep memory across machines and projects
  I want each memory file to have an id that never changes
  So that a tool or an agent can name one file without knowing which project it is filed under today

  ADR 0009. The id is the file's database key, so it survives a move and an erase. The id routes are plural
  (`/v1/memories/{id}`, and `/v1/memories?projectId=` for a project's files); the older `/v1/memory/...` routes keep
  working unchanged and read, write and delete the same file. Owner scoping and the id lookup are whole-stack claims.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario: A pushed file's id is in every answer, and finds the file
    When alice's laptop backs up "notes.md" reading "first words" by id
    Then the push answers an id for "notes.md"
    And the listing and the download give "notes.md" that id
    And reading that id answers "notes.md" at version 1 with no content
    And reading that id with its content reads "first words"

  Scenario: Writing and deleting by id act on the same file, and an erase keeps the id
    Given alice's laptop has backed up "notes.md" reading "first words" by id
    When alice writes "second words" to that id on version 1
    Then the write answers "versioned" at version 2 with that id
    And reading that id with its content reads "second words"
    When alice erases that id with every version
    Then the delete answers "erased" with that id
    And reading that id answers it erased, with no content
    When alice creates that id again reading "third words"
    Then the write answers "created" at version 3 with that id

  Scenario: An id nobody has, or someone else's, is an unknown file
    Given alice's laptop has backed up "notes.md" reading "first words" by id
    And the user "bob" is signed in
    Then bob reading that id is refused as an unknown memory file
    And bob deleting that id is refused as an unknown memory file
    And alice reading a new id is refused as an unknown memory file
    And alice listing memories with no project is refused as a bad request
