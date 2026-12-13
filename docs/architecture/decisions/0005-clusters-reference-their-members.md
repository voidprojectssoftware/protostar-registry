# 0005. A cluster references skills, agents and projects, which do not know about it

- **Status:** Proposed 2026-12-12
- **Date:** 2026-12-12
- **Issue:** voidprojectssoftware/protostar-cli#159 (story 9.2 of epic protostar-cli#154). protostar-cli#160 builds on it.

## Context

The owner wants to group some skills, agents and projects under a name and deliver just those to a machine or container.
Decided in #154: the group is called a cluster, it always means the latest version of each member, and a cluster cannot
contain a cluster. A rename keeps an item in. A deleted item drops out.

Skills, agents and projects are separate modules (ADR 0003), each with its own rename and delete path. A cluster touches
all three.

## Decision

**A cluster is a name and a set of references, in a module of its own, `Clusters/`. Membership is stored by the member's
id, and the database removes it when the member's row is deleted.**

### What can be a member

A **personal** skill, a **personal** agent, or a project. A project brings its own skills, agents and memory, so one of
its skills cannot be added by itself. The registry refuses that by its own problem type, naming the project to add.

### How a deletion reaches the membership

Each membership row has a foreign key to its skill, agent or project, with `ON DELETE CASCADE`. The delete path in
`Skills/` removes a skill row, as it always did, and Postgres removes the membership in the same transaction. Nothing in
Skills, Agents or Projects names a cluster. The reference is declared only in `Clusters/Infrastructure`.

A domain event was the alternative. Events here are dispatched after the commit, so a crash between the two would leave a
member that does not exist, and skills, agents and projects raise no event for a delete today. Every new way to delete one
would also have to remember to raise it. The foreign key holds for all of them, including a delete typed into the database.

Two behaviours follow from using the id:

- A rename changes no id, so the member stays and is shown under its new name.
- An item created later with a deleted item's name has a new id, so it is **not** a member.

### The table

`ClusterMembers` is one table with three nullable references (`SkillId`, `AgentId`, `ProjectId`), plus `ItemId`, which
repeats whichever one is set. A check constraint keeps exactly one set and `ItemId` equal to it. The key is
(`ClusterId`, `ItemId`). It makes a member unique, and it has a second job: EF inserts in key order, so two
requests that add the same items in a different order cannot deadlock (registry#48 was that).

A new kind of member, such as the harness configuration of protostar-cli#34, is one more column.

### Two machines at once

Adding and removing write only membership rows and never change the cluster's own row, so requests from two machines do not
conflict. If both add the same item, the loser of the insert finds it already there and succeeds. Adding a member again, or
removing something that is not one, succeeds and is reported as `unchanged`. One request adds or removes all its items or
none.

### Naming an item

A skill, an agent and a project can share a name, and two projects can have the same one. A request names an item by `name`
and an optional `kind`. A project also answers to its id. A name that fits more than one item is refused with `409` and the
`candidates`. The registry never picks one. A removal looks only among the cluster's members.

### A cluster's name

The rule for access token names (ADR 0006), now shared as `PlainName`: 1 to 64 letters, digits, `.`, `_` or `-`, starting
with a letter or digit. Such a name fits in a URL and a shell command unquoted, and can never look like an option in
`protostar sync NAME`. **`all` is refused too**, in any case: `sync --all` will mean "everything", and `sync all` meaning
one cluster would be a trap. Names are unique per user and compared exactly.

### Read-only access tokens

Listing and showing are marked `AllowReadOnlyTokens()`. Every other cluster endpoint changes something and is not.

## Consequences

- Clusters depend on Skills, Agents and Projects, one way. Deleting the module would change none of them.
- Deleting a cluster deletes its membership rows and no member.
- Membership follows the project, not the folder. A folder linked to another project takes its sessions there, and the
  cluster keeps the project it had, which may now be empty.
- A shallow clone is filed under a stand-in project until a full clone of the same repo is seen. Its sessions then move to
  the repo's project and the stand-in is deleted if nothing else is in it (`ProjectService.ForgetFolderProjectsAsync`).
  Before the delete, Projects raises `ProjectReplaced` naming the repo's project, and `Clusters/FollowReplacedProject`
  points the stand-in's memberships at it; a cluster that already held the repo's project keeps that one membership
  (registry#107). This is the one delete with an event: here something replaces the project, and the foreign key alone
  could only drop the membership. Dispatch comes before the delete, so a crash between them leaves an empty stand-in,
  not a lost member.
- Membership has no history: a cluster does not say what was in it before.

## Options considered

- **Reference by name.** A rename would drop the member, and an unrelated item could take over the name and join.
- **A domain event from each module on delete.** See above.
- **One table per kind of member.** No nullable columns or check constraint, but three of everything in the model for a
  row with two ids.
- **A list of ids in a JSON column on the cluster.** No foreign key, and two machines adding at once would overwrite each
  other.
