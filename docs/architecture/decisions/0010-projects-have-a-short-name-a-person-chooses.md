# 0010. A project has a short name a person chooses, unique per owner

- **Status:** Proposed 2026-12-14
- **Date:** 2026-12-14
- **Issue:** voidprojectssoftware/protostar-registry#163. Amends ADR 0002 ("display name ... latest seen wins", "never matched
  on"); touches ADR 0005 (how a cluster names a project) and ADR 0008 (a stand-in's name).

## Context

The owner, 2026-12-14: "Lets also make it where projects have a human readable name that the human can utilize and change.
The name can't have collisions though. That will let us use it as an ID for when the user wants to do things like linking
without going through the pain of needing to type the massive project name."

Until now `Project.Name` was ADR 0002's display name: a normalised remote URL or a folder name, up to 500 characters, rewritten
by every push that brought a remote ("latest seen wins"). Two of an owner's projects could share it (two clones of one remote
that a fork split apart, two folders named `website`). Commands took a project by id or by that whole string.

## Decision

**Every project has a `Name`: short, unique among the owner's projects, chosen by a person and never changed by a push. What
was the name is now `Origin`: display only, latest seen wins, exactly as ADR 0002 had it.**

### The rule

1 to 64 of `a-z`, `0-9`, `.`, `_` and `-`, starting with a letter or digit, and not a project id (36-character or 32-character
hex Guid). It is the access token and cluster rule (`PlainName`) in lowercase. What a person types is folded to lowercase and
then checked, so `Protostar-CLI` is stored as `protostar-cli`; names are unique and matched ignoring case, with only one
spelling stored and one plain unique index on (owner, name) to enforce it.

Why this rule: it needs no quoting in any shell or URL path, cannot be read as a command-line option, is the rule the CLI
already teaches for tokens and clusters, and refusing id-shaped names means an id always means the project it is. Lowercase
only (rather than case-preserving, case-insensitive) keeps uniqueness a plain index instead of a functional one, and keeps
the name the same everywhere it is shown.

### Defaults

A project the registry creates (from a push, a session, a link's own project, an unlink that separates a fork) is named
from its origin's last path segment, so `github.com/voidprojectssoftware/protostar-cli` and `/home/me/src/protostar-cli` both
give `protostar-cli`:

1. take the text after the last `/` or `\`, once separators at the end are dropped;
2. lowercase `A` to `Z` only (so the SQL copy of the rule agrees: .NET lowercases a few non-ASCII letters to ASCII);
3. make each run of characters outside the rule one `-`;
4. trim `-`, `.` and `_` from both ends, cut to 64, trim the end again;
5. nothing left gives `project`; something that reads as an id gets `project-` in front.

A stand-in for a harness folder nobody can place (ADR 0008) is named from the part of the folder name after its last `-`,
the same way, then `-unplaced`: `-home-me-src-zoe` gives `zoe-unplaced`. That part is a guess at the last path segment, which
ADR 0002 rule 6 forbids for paths and identities. A default name is neither: it only has to be short and recognisable, the
person can rename it, and the origin keeps the folder name whole.

A default another project has gets `-2`, `-3` and so on, the first free; a suffix that would pass 64 shortens the name, never
the suffix. Two pushes creating projects with the same default at once collide on the unique index, and the loser's retry
(the one project resolution already had for keys) picks the next number.

A project that replaces a shallow clone's stand-in (ADR 0002) takes the stand-in's name once the stand-in is deleted, when it
is newer than the stand-in and still has its own default name or a numbered form of it. Otherwise the full clone's project
would end up `tools-2` only because the stand-in held `tools` for a while. A replacement that is older, or that a person
renamed, keeps its own name. A harness folder's stand-in is never inherited from: `-unplaced` is not a name for a checkout.

### Rename

`PATCH /v1/projects/{project}` with `{"name": ...}`, and the MCP tool `rename_project`. A name another of the owner's projects
has is refused with `409` and problem type `project-name-taken`, carrying that project's `projectId` and `name`. The old name
is free at once: nothing redirects from it. The id is the identity that stays (it is what every reference holds); the name is
a handle.

### Where a name is matched

Only where a person (or an agent acting for one) types a project. ADR 0002's rule stands for everything automatic: a push, a
folder, a transcript is resolved by its keys, never by a name or an origin.

Where a project is named exactly (`GET` and `PATCH /v1/projects/{project}`, `POST /v1/projects/link`, a cluster member): an
id is that project; else a name, ignoring case; else a whole origin, ignoring case, as clients older than names typed it. The
first that matches wins, so a name is never shadowed by another project's origin; two projects sharing an origin are refused
with their names to choose from.

Where a project is named loosely (the MCP tools' `project` argument, `get_memory`, the session, search and memory filters):
an id; else a whole name; else text in the name or the origin, with a whole origin winning among several. A whole name picks
that one project, so `web` filters to `web` and not also to `github.com/acme/website`.

### What shows which

Every list and answer that named a project by `name` or `projectName` now carries the short name there: sessions, search hits,
memory, skills and agents, clusters, the MCP tools. Answers about projects themselves carry `origin` as well (`GET
/v1/projects`, `GET /v1/projects/{project}`, resolve, link, rename, `list_projects`), and `GET /v1/memory` carries
`projectOrigin`. Suggestions (`ProjectSuggestions`) still match on the origin's last segment, which is about where a folder
came from, and show the name.

### Migration

`ProjectNames` adds `Origin`, copies `Name` into it, and names every project by the default rule above in SQL, in the order
the projects were created and then by id, so the oldest keeps the plain name and the same rows give the same names on every
database. It then makes the name required, 64 characters, and unique per owner. The C# rule (`ProjectName`) and the SQL are
two copies of one rule; `ProjectNames.feature` seeds colliding origins (including a Windows path, two stand-ins, an id-shaped
folder, a name that collides with a numbered default, and two projects created at the same instant), checks the SQL's names
against the C#'s, and checks that undoing and reapplying the migration gives the same names. `Down` puts the origin back as
the name.

## Options considered

- **Keep one field, frozen after creation. Rejected:** the long string is still useful as provenance and must keep following
  the remote (ADR 0002's reason), and it is not unique.
- **Case-preserving, case-insensitive names. Rejected:** a functional unique index (`lower(name)`) and two spellings of one
  name in output, for no gain a person would notice.
- **Redirect old names after a rename. Rejected** (the issue): the id is the stable identity; a second, hidden name table
  would make "which project is `demo`" depend on history.
- **Defaults from the folder rather than the remote. Not chosen:** the remote's last segment is the repo's name on every
  machine, the folder's is not; with no remote the origin is the folder anyway, so the one rule over the origin covers both.
- **Refuse the origin where a project is named exactly. Rejected:** every client older than names types it, and it is
  unambiguous more often than not.

## Consequences

- A client shows `name` where it showed the long string, and `origin` beside it where it lists or shows projects.
- `memory-stand-in`'s answers now name a stand-in `zoe-unplaced`; `home-me-src-zoe (folder not found)` is its origin.
- Names are per owner, like everything else about a project.
- The `project-names` capability tells a client the registry has all of this.
