Feature: One memory file moves to another project, by its id
  As a developer whose parent folders hold notes about several products
  I want to move one memory file to the project it is about
  So that each note is in its own project, on every machine, without moving the whole folder

  registry#161. The move keeps the file's id and versions and is one transaction. The machines that held it stay with the old
  project, so its copies are dropped and its current version becomes the written one: the old project's download no longer
  serves it, the new one's does. A path the destination already has is refused, naming that file, unless merge is asked for;
  then the two merge by the stand-in rules (ADR 0008) and the moved id reads the survivor (ADR 0009). Whole-stack claims.

  Background:
    Given a running registry
    And the user "alice" is signed in
    And alice's laptop keeps memory "MEMORY.md" reading "parent index" and "protostar-ports.md" reading "port 7860" in the folder "/home/alice/void-projects"
    And alice's desktop then keeps memory "MEMORY.md" reading "protostar index" in the folder "/home/alice/protostar"

  Scenario: A file moves to another project with its id and versions, leaving the old project's download
    When alice moves "protostar-ports.md" of "/home/alice/void-projects" to the project of "/home/alice/protostar"
    Then the move answers the same id, from "/home/alice/void-projects" at "protostar-ports.md", not merged
    And that id reads "protostar-ports.md" under the project of "/home/alice/protostar", at version 1 with no copies
    And downloading the project of "/home/alice/void-projects" serves only "MEMORY.md"
    And downloading the project of "/home/alice/protostar" serves "protostar-ports.md" reading "port 7860" as current
    When alice's desktop records a pull of "protostar-ports.md" at version 1 into "/home/alice/protostar"
    Then that id reads "protostar-ports.md" with the desktop's copy at version 1

  Scenario: A path the destination already has is refused without merge, naming that file, and nothing moves
    When alice moves "MEMORY.md" of "/home/alice/void-projects" to the project of "/home/alice/protostar"
    Then the move is refused as "memory-path-taken", naming the "MEMORY.md" of "/home/alice/protostar"
    And downloading the project of "/home/alice/void-projects" serves "MEMORY.md" reading "parent index" as current

  Scenario: With merge, the destination's file keeps both histories and the moved id reads it
    When alice moves "MEMORY.md" of "/home/alice/void-projects" to the project of "/home/alice/protostar" with merge
    Then the move answers the id of the "MEMORY.md" of "/home/alice/protostar", merged
    And the moved id reads the "MEMORY.md" of "/home/alice/protostar", which has 2 versions
    And downloading the project of "/home/alice/protostar" serves "MEMORY.md" reading "protostar index" as current, the copy changed last
    And downloading the project of "/home/alice/void-projects" serves only "protostar-ports.md"

  Scenario: A new path avoids the collision
    When alice moves "MEMORY.md" of "/home/alice/void-projects" to the project of "/home/alice/protostar" as "parent-index.md"
    Then the move answers the same id, from "/home/alice/void-projects" at "MEMORY.md", not merged
    And that id reads "parent-index.md" under the project of "/home/alice/protostar", at version 1 with no copies

  Scenario: The project is named by its short name as well as its id
    When alice moves "protostar-ports.md" of "/home/alice/void-projects" to the project "protostar"
    Then the move answers the same id, from "/home/alice/void-projects" at "protostar-ports.md", not merged
    And that id reads "protostar-ports.md" under the project of "/home/alice/protostar", at version 1 with no copies

  Scenario: A project nobody has, and a file id nobody has, are refused
    When alice moves "protostar-ports.md" of "/home/alice/void-projects" to the project "no-such-project"
    Then the move is refused as "unknown-project"
    When alice moves a new id to the project of "/home/alice/protostar"
    Then the move is refused as "unknown-memory-file"
