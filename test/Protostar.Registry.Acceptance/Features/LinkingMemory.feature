Feature: Linking a folder to a project carries its memory
  As a developer whose one project is split across folders (one per machine, or a parent folder)
  I want linking a folder to the project to bring the folder's memory with it
  So that the project's memory is in one place, and every machine's next pull brings all of it

  registry#160. A link moves the folder's memory files in the same transaction as the link. A path the project already has,
  typically MEMORY.md, cannot be a second file (the unique index on owner, project and path), so the two merge by the stand-in
  rules of ADR 0008: every version of both is kept, and the moved file's id reads the merged file (ADR 0009). The folder's next
  push resolves by its facts, so it lands in the linked project whatever its machine last synced. Whole-stack claims.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario: Two folders on two machines become one project's memory, with MEMORY.md merged
    Given alice's desktop has backed up "MEMORY.md" reading "desktop index" and "build.md" reading "make all" from the folder "/home/alice/protostar"
    And alice's laptop has backed up "MEMORY.md" reading "laptop index" and "ports.md" reading "port 7860" from the folder "/home/alice/vp-protostar"
    When alice links the laptop's folder "/home/alice/vp-protostar" to the desktop's project
    Then the link answers "ports.md" as moved and "MEMORY.md" as merged
    And the desktop's project lists "MEMORY.md", "build.md" and "ports.md"
    And the laptop's project has no memory left
    And "ports.md" kept its id, which reads it under the desktop's project
    And the laptop's "MEMORY.md" id reads the desktop's "MEMORY.md", which has 2 versions
    And the desktop's project's "MEMORY.md" copies are the desktop's at version 1 and the laptop's at version 2

  Scenario: After the link, the folder's next push lands in the linked project, ignoring a base of the old file
    Given alice's desktop has backed up "MEMORY.md" reading "desktop index" and "build.md" reading "make all" from the folder "/home/alice/protostar"
    And alice's laptop has backed up "MEMORY.md" reading "laptop index" and "ports.md" reading "port 7860" from the folder "/home/alice/vp-protostar"
    And alice has linked the laptop's folder "/home/alice/vp-protostar" to the desktop's project
    When alice's laptop backs up "MEMORY.md" reading "laptop index, edited" on base 1 of its old "MEMORY.md" from the folder "/home/alice/vp-protostar"
    Then the push is filed under the desktop's project as version 3 of "MEMORY.md", with no base

  Scenario: From a project other folders share, only the memory no other folder holds goes with the folder
    Given alice's desktop has backed up "MEMORY.md" reading "repo index" from the checkout "/home/alice/src/demo"
    And alice's laptop has backed up "MEMORY.md" reading "repo index, laptop" and "laptop-only.md" reading "mine" from the checkout "/home/alice/src/demo"
    And alice's desktop has backed up "notes.md" reading "elsewhere" from the folder "/home/alice/notes"
    When alice links the laptop's folder "/home/alice/src/demo" to the project of the desktop's folder "/home/alice/notes"
    Then the link answers "laptop-only.md" as moved and nothing as merged
    And the repo's project still lists "MEMORY.md"

  Scenario: Unlinking moves no memory back
    Given alice's desktop has backed up "MEMORY.md" reading "desktop index" and "build.md" reading "make all" from the folder "/home/alice/protostar"
    And alice's laptop has backed up "MEMORY.md" reading "laptop index" and "ports.md" reading "port 7860" from the folder "/home/alice/vp-protostar"
    And alice has linked the laptop's folder "/home/alice/vp-protostar" to the desktop's project
    When alice unlinks the laptop's folder "/home/alice/vp-protostar"
    Then the unlink answers no memory moved
    And the desktop's project lists "MEMORY.md", "build.md" and "ports.md"
