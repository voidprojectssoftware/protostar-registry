Feature: Memory nobody can place is backed up under a stand-in project
  As someone with memory from folders that no longer exist (deleted checkouts, temporary agent workspaces)
  I want it backed up anyway, under a stand-in project
  So that nothing my agents wrote is skipped, and it moves to the real project if I later find out where it belongs

  ADR 0008. A push that names only the harness's memory folder is filed under a stand-in keyed by machine, harness and
  folder name. A later push that names the folder with facts as well replaces the stand-in: its files move to the real
  project before it is deleted. A path the real project already has cannot be a second file (the unique index on owner,
  project and path), so the two become one file holding every version of both: a whole-stack claim.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario: Memory of a folder nobody can place is filed under a stand-in named after the folder
    When alice's laptop backs up "MEMORY.md" reading "zoe notes" from the harness folder "-home-alice-src-zoe" alone
    Then the push is filed under a project named "home-alice-src-zoe (folder not found)"
    And alice's memory lists that project with 1 file, marked as a stand-in
    And the laptop's copy of "MEMORY.md" there is filed by "-home-alice-src-zoe" at version 1

  Scenario: The same folder lands on the same stand-in from the same machine, and on its own from another
    Given alice's laptop has backed up "MEMORY.md" reading "zoe notes" from the harness folder "-home-alice-src-zoe" alone
    When alice's laptop backs up "port.md" reading "port 1234" from the harness folder "-home-alice-src-zoe" alone
    Then the push is filed under the same stand-in
    When alice's desktop backs up "MEMORY.md" reading "zoe notes" from the harness folder "-home-alice-src-zoe" alone
    Then the push is filed under another project named "home-alice-src-zoe (folder not found)"

  Scenario: Once the folder is placed, its memory moves to the real project and the stand-in goes
    Given alice's laptop has backed up "MEMORY.md" reading "zoe notes", then "zoe notes zanzibar", from the harness folder "-home-alice-src-zoe" alone
    And alice's laptop has backed up "port.md" reading "port 1234" from the harness folder "-home-alice-src-zoe" alone
    When alice's laptop backs up "MEMORY.md" reading "zoe notes zanzibar" from the checkout "/home/alice/src/zoe" in the harness folder "-home-alice-src-zoe"
    Then the push answers "unchanged" at version 2 for "MEMORY.md"
    And the stand-in is gone
    And the repo's "MEMORY.md" has 2 versions and its "port.md" has 1
    And alice's memory lists the repo's project with 2 files, not marked as a stand-in
    And the laptop's copy of "MEMORY.md" there is filed by "/home/alice/src/zoe" at version 2
    And the laptop's copy of "port.md" there is filed by "/home/alice/src/zoe" at version 1
    And searching alice's memory for "zanzibar" finds "MEMORY.md" under the repo's project
    And the stand-in's "port.md" kept its id, which reads it under the repo's project
    And the stand-in's "MEMORY.md" kept its id, which reads it under the repo's project

  Scenario: A MEMORY.md the real project already has keeps both histories in one file
    Given alice's desktop has backed up "MEMORY.md" reading "shared start", then "desktop line", from the checkout "/home/alice/work/zoe"
    And alice's laptop has backed up "MEMORY.md" reading "shared start", then "laptop line", from the harness folder "-home-alice-src-zoe" alone
    When alice's laptop backs up "MEMORY.md" reading "laptop line" from the checkout "/home/alice/src/zoe" in the harness folder "-home-alice-src-zoe"
    Then the push answers "unchanged" at version 3 for "MEMORY.md"
    And the stand-in is gone
    And the repo's "MEMORY.md" reads, by version
      | version | text         | base |
      | 1       | shared start |      |
      | 2       | desktop line | 1    |
      | 3       | laptop line  | 1    |
    And the desktop's copy of "MEMORY.md" there is filed by "/home/alice/work/zoe" at version 2
    And the laptop's copy of "MEMORY.md" there is filed by "/home/alice/src/zoe" at version 3
    And downloading the repo's memory serves "MEMORY.md" at version 3, the copy changed last
    And the stand-in's "MEMORY.md" id reads the repo's "MEMORY.md", which answers with its own id
    And writing to the stand-in's "MEMORY.md" id on version 3 versions the repo's "MEMORY.md"

  Scenario: A push that names neither facts nor a usable harness folder is refused
    When alice's laptop backs up "MEMORY.md" with neither facts nor a harness folder
    Then the push is refused as invalid
    When alice's laptop backs up "MEMORY.md" from the harness folder "../escape" alone
    Then the push is refused as invalid
