# 0012. Every version records where it came from

- **Status:** Accepted 2026-12-14
- **Date:** 2026-12-14
- **Issue:** registry#164. The CLI half is in protostar-cli (it sends the header and shows the record).

## Context

The owner, 2026-12-14:

> "Lets ensure we are tracking metadata on the resources we are syncing as well that is useful such as the operating
> system it comes from."

What existed, checked on `main` (edcfa6f): every synced thing kept a machine id (skill and agent versions
`PushedFromMachineId`, memory versions `MachineId`, transcripts `MachineId` and `SourcePath`, snapshots per machine).
The machine row has `Name` and `OperatingSystem`, but those are the machine's values *now*: an old version read through
them shows today's name and system, and a machine reinstalled from Linux to Windows rewrites the history of everything it
ever pushed. Nothing recorded the system's version, the architecture, the CLI or harness version, or the folder a skill
or memory came from, and most answers did not say where a version came from at all.

## Decision

**One record, captured once at push time, kept on each version.** `Provenance` (`Common/Provenance.cs`) is a value object
shared by every module: machine id, machine name then, operating system family (`linux`, `windows`, `macos`) and version
(`11 26100`, `ubuntu 24.04`), architecture, CLI version, harness and harness version, and source (the folder pushed from).
Every field may be `null`, meaning unknown. It is stored as one `jsonb` column, `Provenance`, on `SkillVersions`,
`AgentVersions`, `MemoryFileVersions`, `MachineSnapshotVersions` and `Transcripts`, mapped once by convention in
`RegistryDbContext`, not copied per module. It is never updated: a version is what was pushed, from where it was pushed.
A transcript is one file rather than a line of versions, so its record is its latest registration's, as its machine and
path already are.

**The client reports itself in one request header, per push.** `Protostar-Provenance` carries `key=value` pairs
separated by `;`, values percent-encoded: `os`, `os-version`, `arch`, `cli`, `harness`, `harness-version`, `source`. A
header rather than a body field because every push endpoint has its own body (multipart for skills and agents, JSON for
memory, snapshots and transcripts), a header is sent once however many files or skills the push carries, and a registry
from before this ignores it. Endpoints pass it to the service on `RegistryCaller.ProvenanceHeader`;
`PushProvenance.CaptureAsync` reads it once per request, adds the machine row's name and system as they are at that
moment, and every version the push stores gets the same record.

**It is provenance, never trusted.** A malformed pair is skipped, an unknown key ignored, an over-long header (4 KiB)
ignored whole, values trimmed, cut (100 characters, 1,000 for the source) and stripped of control characters. A push is
never refused for what the header says. The operating system the client reports wins over the row's, which it set when
it registered; the machine name always comes from the row, so the header cannot name a machine.

**The registry knows the harness better where it has one.** A snapshot's and a stand-in memory folder's harness, and a
transcript's, replace the header's. A transcript's record has no source: `SourcePath` is the file's own.

**Old rows stay unknown.** The migration adds nullable columns and fills nothing. A version from before has only its
machine id (from its own column) in answers, and the rest `null`; filling it from the machine row would state today's
name and system as if they were then's, which is the defect this fixes. An older CLI that sends no header still pushes,
and its versions still record the machine's name and system at push time, since the registry reads those from the row.

**Shown wherever a version is.** Answers carry `provenance`: each entry of `GET /v1/skills/{name}/versions` and
`/v1/agents/{name}/versions`, the current version's in the skill and agent lists and reads, the version's in a read of one version (`/files`, `/content`), each memory file version and
the version a content read returns, the current version of each snapshot and the version a snapshot read returns (registry#191), each transcript, and each search hit. MCP's list tools for
skills and agents, memory file records, session records and search hits carry it too. The capability `version-provenance` says a
registry keeps and shows it.

## Privacy

Nothing new identifies a person. The machine's name was already held by its row. The source has the home folder replaced
by `~` by the CLI, and again by the registry in case a client did not (`/home/<name>`, `/Users/<name>`, `/root`,
`<drive>:\Users\<name>` on any drive, and WSL's `/mnt/<drive>/Users/<name>`, the last two in any case; registry#191), so no user name reaches it through a path; this is stricter than `SourcePath`, which a
transcript has always sent absolute. No user names, no account ids, no host addresses. The record is never put on a span
or in a log (ADR 0011): only the machine id, as before.

## Consequences

- A version's history says where each push came from as it was then, after the machine is renamed, reinstalled or gone.
- Five tables grow by a small `jsonb` value per version; the push does one extra indexed lookup of the machine row.
- Named configuration versions are not covered: a copy from a snapshot already records that machine's name and system
  at copy time (`SourceMachineName`, `SourceOperatingSystem`), and a document sent as it is has no machine.
- A search hit carries the record of what it found: a session's registration, a memory file's latest version, an agent's
  current version.
- A new field is a new key in the header and the record; an old registry ignores the key, an old CLI never sends it.
