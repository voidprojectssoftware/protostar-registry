# 0023. A change to a memory file checks, when it saves, that the file is the one it read

- **Status:** Accepted
- **Date:** 2026-12-23
- **Issue:** registry#341. Follows registry#335 (split queries for whole memory files).

## Context

`memory edit` names the version it was made from, and the registry refuses it as stale when that version is no longer current, so two
machines editing one note at once never silently drop one of the edits (WritingMemory.feature). Until now the refusal rested on two
things: the request read the whole file (its row, every version and every copy) in one statement, and two edits from one version both
stored the next version number, which the unique index on (file, number) refused for one of them.

In CI, on release PR #340, two edits from version 1 were both answered 200. registry#335 (PR #339) had moved every load of a whole memory
file to split queries, which read the row, the versions and the copies in three statements, each at its own moment. A scenario that holds
one edit between the first two statements (`CommandGate` in the acceptance host) and stores the other edit meanwhile fails every time: the
held edit reads the row from before the other edit (no written version, so its copy's version 1 is current) and the versions from after it
(1 and 2). Version 1 passes as current, the next number is 3, nothing collides, and version 3 is stored over version 2 with base 1.

The same scenarios found older races that one statement never closed, because they are between the load and the save, where nothing in the
database looked at what had changed:

- An edit back to an older version's content stores no version, so it meets no unique index: from version 2, one edit back to version 1's
  content and another to new content were both stored (it fails on #339's parent too).
- A pull recorded at version 1 while an edit stores version 2 points its copy at version 1 as the most recently changed, which takes the
  note back for every machine.
- A merge (`memory move --merge`, a folder link, a stand-in replaced) deletes the moved file's row, and the cascade deletes a version a push
  stored meanwhile.
- An erase deletes the versions it read, so a version stored meanwhile would stay, and a push that read the file before the erase brought the
  erased content back once the reads were split.

## Decision

**Every save of a change to a memory file checks that the file's row is still the one it read, and every load for a change reads the file
as it was at one moment. A request that loses either check reads again and decides again over what won.**

- **The row version.** `MemoryFile` maps Postgres's system column `xmin` as its row version (`IsRowVersion`, as `Transcript` already does).
  EF puts it in the `WHERE` of the row's `UPDATE` or `DELETE` and refuses the save (`DbUpdateConcurrencyException`) when no row matches.
  No column is created; the migration `MemoryFileRowVersion` only records the model.
- **Every change writes the row.** The check happens only when the row is written. Most behaviors of `MemoryFile` set `UpdatedAt`, but not
  all (refiling a stand-in's copy changes only the copy), so `MemoryFileRowGuard`, a save interceptor, marks the row of any unchanged file
  whose versions or copies changed as written, with the value it has. It is a rule of the unit of work, so a behavior added later is
  covered without remembering it. Without it, a push that places a folder and refiles the stand-in's copy over the checkout's copy, held
  while that checkout pushes a new version, points the copy back at the stand-in's older version (MemoryRaces.feature, the refiling
  scenario): only the copy row is written, and nothing checks it.
- **A load for a change is one moment.** `MemoryFileQueries.LoadWholeAsync` keeps split queries (a version holds its content, and one
  query over two collections would repeat each version once per copy), then reads each row version again. Since every change writes the
  row, an unchanged row version means nothing changed the file between the statements. A changed one throws `MemoryFileReadRaceException`.
  This matters for the answers that save nothing: a stale or exists refusal, an unchanged edit, a pull that is no longer current.
- **A lost race is made again.** `MemoryRace.Lost` names the three failures: a torn read, a refused save, a unique violation. Write, push,
  pull record, delete, move and the stand-in's memory following its replacement retry on them up to twice, as the push already did for unique
  violations; a folder link answers `ChangedMeanwhile` ("Run it again"), as it already did for a push that created a path in the destination.
  A refused save inside `SaveChangesRacingAsync` of memory files only is logged at Debug, like a lost insert race.

## Consequences

- Two edits from one version can never both be stored, whatever moment each reads and saves at, and the same holds for every other change to a
  file: the database refuses the one that saved second over a file it did not read.
- Two pushes of one file from two checkouts at the same moment both wrote the file's row before, the second over the first without
  looking. Now the second is refused and applied again over the first. That costs a retry where both went straight through, and it is
  what makes a push that raced an erase or a merge safe.
- A change that loses three times in a row still answers 500, as before.
- The acceptance host can hold any database command (`CommandGate`), and MemoryRaces.feature and WritingMemory.feature hold one request at
  each point that mattered here, so a race of this kind is tested by making it happen rather than by luck.

## Alternatives considered

- **Back to one statement (`AsSingleQuery`) for the loads.** Closes the torn read, at the cost #335 named, but not the races between load
  and save, which are older than #339.
- **A transaction at REPEATABLE READ around load and save.** Reads one snapshot and fails a save over a row changed since with a
  serialization error. It needs every caller to open a transaction inside the execution strategy, and the push and the folder moves save in
  more than one place in one request; the row version gives the same guarantee to the saves as they are.
- **A conditional insert of the next version.** Covers edits that store a new version, but not an edit back to an older version, a pull
  record, an erase or a merge, which store none.
