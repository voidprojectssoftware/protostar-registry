# 0008. Memory nobody can place is filed under a stand-in project

- **Status:** accepted 2026-12-13 (the owner agreed the direction on voidprojectssoftware/protostar-cli#219)
- **Date:** 2026-12-13
- **Amended by:** [ADR 0010](0010-projects-have-a-short-name-a-person-chooses.md): the name of rule 3 is now the
  stand-in's `origin`; its short name is the folder name's last `-` part with `-unplaced`, such as `zoe-unplaced`.
- **Issue:** voidprojectssoftware/protostar-cli#219 (E8, after cli#218 and cli#164). Extends ADR 0002 (project identity):
  a fifth kind of key, and a project that stands for a harness folder rather than a directory.

## Context

ADR 0002 files memory under the project of the checkout its harness folder belongs to, found by encoding known paths
forward, never by decoding the folder name (rule 6). After cli#218 the CLI finds that checkout from a transcript, a
borrowed transcript, the folder it runs in, its ledger, or a search of the disk. What is left is memory whose checkout
is gone (deleted repos, `kirocrew-workspace-...` agent workspaces) or whose name fits more than one directory. Until
now the CLI skipped it, forever, and reported it on every `setup`.

`MemoryFile.ProjectId` is required, and every memory query (list, content, search, MCP, pull) is grouped by project.

## Decision

**Memory nobody can place is filed under a stand-in project, keyed by machine, harness and folder name. When a later push
places the folder, the stand-in is replaced by the real project through the existing `ProjectReplaced` path, and its
memory moves there first.**

1. **A new key kind, `HarnessFolder`**, keyed `<machine id>:<harness>:<folder name>`. A push carrying `harnessFolder`
   (`harness`, `name`) and no `project` resolves by that key alone: the same folder from the same machine finds the same
   stand-in, the same name from another machine is another folder and gets its own. Nothing else matches it: no link, root
   commit or folder key can apply to a folder with no known path. The name is kept as the harness wrote it.
2. **A stand-in is an ordinary project.** `Project.StandsOnlyForFolders` counts `HarnessFolder` keys with `Folder` keys, so a
   project keyed by nothing else can be replaced. Its memory lists, reads, searches, edits and deletes like any project's.
   Its copies are filed by the folder name, since no directory is known.
3. **Display name: the folder name as written, leading dashes dropped, with ` (folder not found)`.** For example
   `home-me-src-zoe (folder not found)`. Display only, never matched on. Not a decode: picking a "last segment" by
   splitting on `-` would guess (`-src-my-repo` may be `/src/my-repo` or `/src/my/repo`), which rule 6 forbids for the
   same reason it forbids decoding the path.
4. **Placing the folder.** A push carrying both `project` facts and `harnessFolder` resolves the facts as always, then
   replaces the folder's stand-in, if there is one, with that project (`ProjectService.ReplaceStandInAsync`):
   `ProjectReplaced` is dispatched before the stand-in is deleted, so its cluster memberships (ADR 0005) and its memory
   follow it first. This machine's copies, filed by the folder name, are then filed under the checkout's folder in the
   same save as the push's own files.
5. **Memory follows through a `ProjectReplaced` handler** (`MemoryFollowsReplacedProject`). A path the replacement has no
   file at is moved as it is. A path it already has, typically `MEMORY.md` backed up from another machine, cannot become a
   second file (the unique index on owner, project and path). The replacement's file takes the stand-in's in
   (`MemoryFile.Absorb`): the stand-in's versions, oldest first, are matched by content; content already there keeps its
   number, new content takes the next number with its sender, time and base (renumbered) kept. Its copies come across at
   the renumbered versions; for the same machine and folder the copy changed last wins. The file is then what it would have
   been had those pushes been filed there from the start, so `Current` and the CLI's pull treat it as any two machines'
   parallel edits: the most recent copy is current, and the other machine gets a conflict copy or a `MEMORY.md` line merge,
   never an overwrite. No content of either file is lost, and none is stored twice.
6. **The rules of a push still hold during the move.** Content erased from either file is not taken in, and a file erased in
   the real project takes nothing in: the user erased that path, and a push of it would be refused too. This is the one
   case where the stand-in's content does not survive the move. New content brings a deleted file back; old content does
   not.
7. **Guarded by the `memory-stand-in` capability.** A registry without it answers `400` (`project is required`) to a push
   without facts, so a client checks the capability and, on a registry without it, skips the folder with the reason it
   always gave.
8. **No pull into a stand-in.** It has no checkout on any machine, so nothing is written for it. `GET /v1/memory` marks it
   `standIn: true`, so a client can tell it from a project merely not checked out here: the CLI's `memory list` shows its
   files under it, and `memory pull` neither writes it nor asks the user to clone it.

## Options considered

- **A nullable `MemoryFile.ProjectId` ("unfiled" memory). Rejected** (owner, cli#219): every project-grouped query would
  need an unfiled case, and adopting orphans later would need a path of its own. A stand-in gets listing, search, MCP,
  delete and the replacement path for free.
- **Keying the stand-in by folder name alone, across machines. Rejected:** the same name on two machines is two folders
  (two users' `/tmp/scratch`), and merging their memory is the wrong merge ADR 0002 refuses for non-git folders.
- **Refusing the move on a path clash, as linking refuses for skills. Rejected:** skills and agents have one version line
  each, so merging two is a merge of unrelated histories. A memory file already is many machines' copies of one note with
  parallel versions, which `Absorb` produces exactly; refusing would leave the memory stranded under the stand-in.
- **Moving the files in the push itself, without `ProjectReplaced`. Rejected:** the stand-in's cluster memberships must
  follow too, and the replacement path already orders "follow, then delete" so a crash leaves an empty stand-in, never a
  lost reference.
- **Amending ADR 0002 instead. Not chosen:** 0002 is about directories; this is about memory that has none. 0002's rules
  are unchanged, and this record points back to it.

## Consequences

- A stand-in left empty by a crash between the follow and the delete is replaced again by the next placing push, which the
  CLI sends until one succeeds. A placing push whose save failed after the replace finds its copies under the folder name
  and files them again.
- A stand-in can only be placed by a push from the machine that made it: only that machine knows the folder. Linking a
  stand-in to a project by hand is not offered yet.
- The CLI must send a placing push even when nothing changed, and must not trust the version numbers its ledger recorded
  under the stand-in: after `Absorb` they may be renumbered. It sends every file once, with no base, and records the
  versions the registry answers (protostar-cli#219).
