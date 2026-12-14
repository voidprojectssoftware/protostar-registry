# 0009. Every resource has its own id

- **Status:** accepted 2026-12-14 (the owner's direction on voidprojectssoftware/protostar-registry#155)
- **Date:** 2026-12-14
- **Issue:** voidprojectssoftware/protostar-registry#155 (E8, voidprojectssoftware/protostar-cli#153), which applies it to memory
  files. The other resources follow in a sibling issue. Builds on ADR 0002 (project identity) and ADR 0008 (stand-in projects).

## Context

The owner, 2026-12-14: "each memory needs to have a unique ID. Most resources need to have a unique ID completely on their own
anyway even if they have a compound key." And, the same day: "all resources should have a stable id even if they move projects
or machines."

Most registry rows already have a `Guid` key, but the API rarely shows it. A memory file is addressed only as project and path
(`/v1/memory/{projectId}/files?path=`), so nothing outside the registry can name one except by a compound key, and that key
changes when the file moves: a stand-in project replaced by the real one (ADR 0008) moves its files, and a path the real
project already had merges two files into one (`MemoryFile.Absorb`). A tool, an agent or a note that recorded "project X,
path Y" then points at nothing, or at a different file.

## Decision

**Every resource the API returns carries `id`: a value the registry assigns, that never changes for the life of the resource
and is never given to another. Natural and compound keys (a name, project and path, harness and key) stay as unique lookups and
keep working: they are how a client finds a thing, not what it is.**

1. **An id survives a rename, a move to another project, and a move between machines.** It is the row's key, not derived from
   any field that can change: not the name, not the project, not the machine or folder a copy came from. A renamed skill, a
   memory file moved to another project, a resource whose copies now live on other machines, and a project whose display name
   changed all keep their ids.
2. **An id survives deletion while the row survives.** A deleted or erased memory file keeps its row (it is the marker that
   refuses old content), so it keeps its id, and a create at the same path brings the same file back with the same id. A new
   id is minted only for a new row.
3. **When two resources merge, the survivor keeps its id and the absorbed id still resolves to the survivor.** A lookup by the
   absorbed id answers the survivor with the survivor's own `id`, so a client can tell it was redirected and record the new
   one. Ids absorbed by the absorbed resource carry over, so a chain of merges still resolves.
4. **Ids are never reused.** They are random `Guid`s, and an absorbed id is kept by its survivor rather than freed.
5. **Each resource gets a route by id** next to its natural-key routes, behaving as they do, and a capability names it.
6. **A child is addressed through its parent.** Versions and copies have ids in the database, but they are not exposed unless a
   route needs them: a version is a file id and a number.
7. **Every resource is named in the plural, in API routes and CLI commands alike** (the owner, 2026-12-14): `/v1/memories/{id}`,
   `/v1/memories?projectId=`, `protostar memories`. A collection is `/v1/<resources>`, filtered by query parameters; one resource
   is `/v1/<resources>/{id}`. A route that predates this rule keeps working unchanged for the clients that use it, and is marked
   deprecated in OpenAPI, which names its replacement. It is removed only with a new API major. The CLI's commands are renamed
   in voidprojectssoftware/protostar-cli#247.

### Memory files (this issue)

- `id` in every memory answer: the file listing, the content download, each push and pulled outcome (absent for a path the
  registry has no file for), and the answers of a write and a delete.
- `GET /v1/memories?projectId=` lists a project's files, as `GET /v1/memory/{projectId}` does.
- `GET /v1/memories/{id}` answers one file (project, path, versions, copies; with `content=true` or `version`, the content).
  `PUT` and `DELETE` on the same path write and delete it as the project and path routes do. The MCP tools `list_memory` and
  `get_memory` return the id; `get_memory` and `edit_memory` take `id` instead of `project` and `path`. Capability
  `memory-file-ids`.
- Every `/v1/memory/...` route keeps working unchanged and is marked deprecated in OpenAPI. Their plural replacements for
  pushing, downloading, recording a pull and writing by path are not added here; they come with the issues that next change
  those routes.
- **Absorbed ids are an array column on the survivor, `MemoryFile.AbsorbedIds` (`uuid[]`).** `Absorb` appends the other file's id
  and the ids it had absorbed, before anything else it does, so even an erased survivor keeps them. A lookup tries the key first
  and only then the owner's files' `AbsorbedIds`, so the common case is a primary key read.

## Options considered

- **An alias table (`MemoryFileAliases`: alias id, file id). Not chosen.** It is the general form and would serve every resource,
  but for memory it is a second table, a second EF entity in the aggregate, and a re-pointing step when an absorbing file is
  itself absorbed (its alias rows must move, or be deleted with it and added again in one save). The array is one column on the
  aggregate root, moves with it, follows the `ErasedHashes` precedent (also a set of facts about content the file took in), and
  re-pointing is "copy the array". If a later resource needs merges across aggregates, a table is the place to start then.
- **A merged-into pointer on the absorbed row (keep it, mark it `MergedInto = survivor`). Rejected.** The absorbed file belongs to
  the stand-in project, which is deleted right after (ADR 0008), and the memory file's project foreign key restricts that delete.
  Keeping the row means re-filing it somewhere, keeping a tombstone row per merge, and excluding those rows from every memory
  query (listing, search, pull, counts). Every one of those queries would need the extra filter forever.
- **Deriving the id from the compound key (a hash of owner, project and path). Rejected:** it changes on a move, which is the
  problem being solved.
- **Exposing version and copy ids. Not done:** nothing needs them, and a version is already named by its file and number.

## Consequences

- A client that records a memory file's id can find it after its stand-in is replaced, merged or not, without knowing either
  project. The CLI shows ids and takes them wherever it names one file, on registries that list `memory-file-ids`.
- One migration adds `MemoryFiles.AbsorbedIds` (default empty). Existing files keep the ids they had; nothing is backfilled,
  because merges before this release deleted the absorbed rows and those ids were never shown to anyone.
- Search has no index on `AbsorbedIds`. The fallback lookup scans one owner's memory files, which are few; an index can be added
  if that changes.
- Two follow-ups build on this one and are not part of it: voidprojectssoftware/protostar-registry#160 (linking a project
  carries its memory, merging files at the same path) and voidprojectssoftware/protostar-registry#161 (moving one memory file to
  another project by id). Both reuse what this record adds: a move keeps the file's id (`MoveTo`), and a merge goes through
  `Absorb`, which records the absorbed id on the survivor, so `GET /v1/memories/{id}` keeps answering for either.
- The other resources (skills, agents, sessions, clusters, projects, configurations) are the sibling issue. Most already have a
  `Guid` key; the work there is showing it, routing by it, and deciding what "merge" means for each. A project replaced by another
  (ADR 0008) is the next case for rule 3.
