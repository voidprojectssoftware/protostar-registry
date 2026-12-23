Feature: A change to a memory note that loses a race is made again over what won, never over what it read
  As a developer whose machines and agents change one memory note at the same moment
  I want each push, pull record, erase and move to be applied to what another one stored first, or refused
  So that no change to a note silently drops what another change stored, and nothing erased comes back

  Each scenario holds one request at a point in the database (registry#341): after it read the note's row and before its
  versions, or after everything it decides on was read and before it saves. Another request is answered meanwhile, and
  then the first goes on. Without a check in the database, the first saves what it decided over a note that has changed.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario: A push that reads a note while it is erased does not bring the erased content back
    Given alice's laptop has backed up "secret.md" reading "token aardvark one" in "/home/alice/a"
    When her desktop's push of "secret.md" reading "token aardvark one" in "/home/alice/a" is held between reading the note and its versions
    And alice's erase of every version of "secret.md" in "/home/alice/a" is answered meanwhile
    And the held request goes on
    Then the held push answers "erased" for "secret.md"
    And no row of the database holds "aardvark"
    And the registry logged no errors

  Scenario: An erase that read a note before an edit was stored erases the edit too
    Given alice's laptop has backed up "secret.md" reading "token aardvark one" in "/home/alice/a"
    When alice's erase of every version of "secret.md" in "/home/alice/a" is held just before it saves
    And alice's edit of "secret.md" in "/home/alice/a" from version 1 to read "token aardvark two" is answered meanwhile
    And the held request goes on
    Then the held erase answers "erased" with 2 versions
    And no row of the database holds "aardvark"
    And the registry logged no errors

  Scenario: A pull recorded while an edit is stored does not take the note back to the version pulled
    Given alice's laptop has backed up "port.md" reading "port 1234" in "/home/alice/a"
    When her desktop's record of pulling "port.md" at version 1 into "/home/alice/a" is held just before it saves
    And alice's edit of "port.md" in "/home/alice/a" from version 1 to read "port 5678" is answered meanwhile
    And the held request goes on
    Then the held record answers "notCurrent" for "port.md"
    And "port.md" in "/home/alice/a" is at version 2 reading "port 5678"
    And the registry logged no errors

  Scenario: A merge that read a note before a push to it was stored keeps what the push stored
    Given alice's laptop has backed up "MEMORY.md" reading "notes of a" in "/home/alice/a"
    And alice's laptop has backed up "MEMORY.md" reading "notes of b" in "/home/alice/b"
    When alice's merge of "MEMORY.md" in "/home/alice/a" into the project of "/home/alice/b" is held just before it saves
    And her laptop's push of "MEMORY.md" reading "notes of a, and more" in "/home/alice/a" is answered meanwhile
    And the held request goes on
    Then the held merge is answered 200
    And "MEMORY.md" in "/home/alice/b" has a version reading "notes of a, and more"
    And the registry logged no errors

  Scenario: Placing a folder that refiles a copy while a push from that checkout is stored keeps what the push stored
    The placed push changes only a copy of "a.md" (the stand-in's copy is refiled under the checkout), not the file's row, so
    only a save that writes the row anyway can see that the push changed the file meanwhile.

    Given alice's laptop has backed up "a.md" reading "one" in "/home/alice/a"
    And alice's laptop has backed up "a.md" reading "one, as the old notes had it" from the harness folder "-mnt-old-notes", which nobody has placed
    When her laptop's push of "b.md" reading "new" in "/home/alice/a", placing the harness folder "-mnt-old-notes", is held just before it refiles a copy
    And her laptop's push of "a.md" reading "two" in "/home/alice/a" is answered meanwhile
    And the held request goes on
    Then the held push answers "created" for "b.md"
    And "a.md" in "/home/alice/a" is at version 3 reading "two"
    And the registry logged no errors
