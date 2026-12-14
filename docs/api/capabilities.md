# Capabilities

`GET /v1/meta` is public and answers with the registry's version, the API majors it serves, and its
**capabilities**: stable names for the features added within API v1 that this build has.

```json
{
  "service": "protostar-registry",
  "version": "0.2.0",
  "apiMajors": [1],
  "capabilities": ["skills", "stale-skill-push", "project-skills", "skill-rename", "skill-delete", "skill-tombstones",
                   "skill-tombstone-hashes", "sessions", "transcript-lookup", "transcript-prefix-lookup", "session-skills", "redacted-read",
                   "projects", "memory", "memory-content", "memory-base-versions", "search",
                   "memory-redacted-read", "agents", "agent-content", "session-agents", "agent-search",
                   "agent-tombstone-hashes", "access-tokens", "clusters",
                   "memory-write", "skill-redacted-read", "memory-pulled-copies",
                   "pushing-machine", "session-delete", "memory-delete"]
                   "pushing-machine", "session-delete", "config-snapshots"]
}
```

The API major says whether a client and a registry share a wire contract at all. A capability says whether
a registry that shares it has a particular feature. A shared registry can lag behind the CLI by a release
or more, so a client checks for a name before it uses that feature. When the name is missing, the client
says "this registry does not support memory yet; upgrade it" instead of failing on a 404.

## The rule

- A name is added in the same change that ships its feature.
- A name is never removed or renamed within API v1. A feature that goes away is a breaking change, and
  that means a new API major.
- Names are lowercase kebab-case, and are compared exactly.
- A client ignores names it does not know.

The names are defined in one place, `src/Protostar.Registry.Api/ApiCapabilities.cs`, with a doc comment
on each saying what a client may rely on. A unit test checks that every name is unique and kebab-case.
The acceptance feature `Capabilities.feature` pins the list and uses each feature once, so a name cannot
be added or dropped unnoticed, and cannot stay listed after its feature is gone.

## The names

| Name | What a client may rely on when it is listed |
|---|---|
| `skills` | Push global skills one at a time or in bulk (`POST /v1/skills`, `/v1/skills/bulk`), list them with a content hash each (`GET /v1/skills`), and download a version (`GET /v1/skills/{name}/files`). |
| `stale-skill-push` | A push may send `baseVersion`. If that version is no longer current and the content differs, the push is refused with `409` and problem type `stale-skill-version`, carrying `currentVersion`. |
| `project-skills` | Skills may belong to a project. A push sends the folder's facts in `project`, and reads take `projectId` or `includeProjects`. Project skills follow a folder when it is linked or unlinked. |
| `skill-rename` | `POST /v1/skills/{name}/rename` renames a skill in place, keeping its versions. |
| `skill-delete` | `DELETE /v1/skills/{name}` deletes a skill with every version. |
| `skill-tombstones` | Deleted and renamed names are remembered. The list carries `removed` and each skill's `firstVersion`, and a push from a copy of a removed skill is refused with `409` and problem type `skill-deleted` or `skill-renamed`. |
| `skill-tombstone-hashes` | Each name in the list's `removed` carries `versions`: every version the skill had under that name, as `{version, contentHash}` (the same hash the list gives a skill). A client can tell a copy it has no sync record of is a copy of the removed skill without uploading it. Empty for a skill deleted before this capability. |
| `sessions` | Register machines (`/v1/machines`), register transcripts and append to them chunk by chunk, download them, read their parsed summaries, and list them. |
| `transcript-lookup` | `POST /v1/transcripts/lookup` returns many transcripts' stored positions in one request. |
| `transcript-prefix-lookup` | `GET /v1/transcripts?keyPrefix=7d3c&limit=11` returns the caller's transcripts whose key starts with `keyPrefix`, ignoring case, up to `limit`. A prefix shorter than 4 characters, or with a character no key can hold, is refused with `400`. |
| `session-skills` | `GET /v1/transcripts/{harness}/{key}/skills` lists the skills the transcript invoked (a session's list includes its subagents'), each with `name`, `uses`, `firstUsedAt` and `lastUsedAt`. A name that matched one of the caller's registry skills (personal first, then the session's project, as Claude Code loads them) carries `skillId` and, when a version had been pushed by two minutes after the last use (the CLI's capture hook backs a skill up just after it is used), the inferred `version` with `versionInferred: true`. `currentName` is the matched skill's name now, which differs from `name` once it was renamed (an older registry leaves it out; a client reads its absence as `name`). A skill matches only if it held the name by then: one renamed into the name, or one that took the name over from a removed skill, after that time does not, and the second reads as `deleted: true`. `deleted: true` marks a skill since deleted. Plugin skills (`plugin:skill`) match nothing. |
| `redacted-read` | A transcript download takes `redacted=true` and returns the content with known secrets replaced by markers. Every JSON line is still JSON. |
| `projects` | Sessions are filed under projects shared across machines (ADR 0002). A folder can be resolved (`POST /v1/projects/resolve`), linked (`/link`) and unlinked (`/unlink`). |
| `memory` | Push a project's changed and deleted memory files (`POST /v1/memory`), and list projects and files (`GET /v1/memory`, `/v1/memory/{projectId}`). |
| `memory-content` | `GET /v1/memory/{projectId}/content` downloads a project's memory files with their bytes, for pull. |
| `memory-base-versions` | A pushed memory file may carry `baseVersion`, which is kept as the new version's base. Content downloads carry each file's `history` of versions and bases, and `deletedOn`, the copies that deleted it. |
| `search` | `GET /v1/search` searches the caller's sessions and memory, with secrets redacted. |
| `memory-redacted-read` | `GET /v1/memory/{projectId}/content` takes `redacted=true` and returns each file's content with known secrets replaced by markers such as `[redacted:github-token]`; `sha256` and `size` then describe the redacted bytes. |
| `agents` | Custom agents (ADR 0003). `POST /v1/agents` pushes one agent file (one multipart file part named by its path in the agents folder) with `baseVersion` and `project` as for skills; a stale push is refused with `409` and problem type `stale-agent-version`, and a push from a copy of a removed agent with `agent-deleted` or `agent-renamed`. `GET /v1/agents` lists them (with `includeProjects`, `projectId`, `removed` and `firstVersion`); `POST /v1/agents/{name}/rename` and `DELETE /v1/agents/{name}` rename and delete. Project agents follow a folder when it is linked or unlinked, named in `movedAgents`. |
| `agent-content` | `GET /v1/agents/{name}/content` returns one version of an agent: `name`, `projectId`, `version`, `description`, `path`, `contentHash`, `pushedAt`, `redacted`, `size` and the file as base64 `content`. `projectId` and `version` select as for skills (omitted: the personal agent, the current version). `redacted=true` returns the file with known secrets replaced by markers, and `size` describes the redacted bytes; `contentHash` is always the stored file's. An agent or version the caller does not have is `404` with problem type `unknown-agent`. |
| `session-agents` | `GET /v1/transcripts/{harness}/{key}/agents` lists the caller's custom agents the transcript delegated to (Agent or Task tool calls by `subagent_type`; a session's list includes its subagents'), each with `name`, `uses`, `firstUsedAt`, `lastUsedAt`, `agentId`, `projectId` and, when a version had been pushed by two minutes after the session ended (the CLI backs agents up at `SessionEnd`), the inferred `version` with `versionInferred: true`. Names match the session's project first, then personal agents, as Claude Code loads them. Built-in and plugin agent types are never listed. `currentName` is the matched agent's name now, which differs from `name` once it was renamed (an older registry leaves it out; a client reads its absence as `name`). An agent matches only if it held the name when the session ran: one renamed into the name, or one that took the name over from a removed agent, after the session does not, and the second reads as `deleted: true`. `deleted: true` marks an agent since deleted. |
| `agent-search` | `GET /v1/search` takes `kind=agent` and searches the caller's custom agents (each one's current file, redacted); a hit has `name`, `version`, `description`, `projectId`, `date` and `snippet`. Without `kind`, search still covers sessions and memory only. |
| `agent-tombstone-hashes` | Each name in the agent list's `removed` carries `versions`: every version the agent had under that name, as `{version, contentHash}` (the same hash the list gives an agent: SHA-256 of the file's bytes, uppercase hex). A client can tell a copy it has no sync record of is a copy of the removed agent without uploading it. Empty for an agent deleted before this capability. |
| `access-tokens` | Access tokens for machines without a browser ([ADR 0006](../architecture/decisions/0006-access-tokens.md)): `POST`, `GET` and `DELETE /v1/access-tokens` from a signed-in client; a token is sent as `Authorization: Bearer` on any other API request. `GET /v1/access-tokens/current` describes the one in use. A read-only one is refused with `403` and problem type `read-only-access-token` by everything that can change something. |
| `clusters` | Clusters ([ADR 0005](../architecture/decisions/0005-clusters-reference-their-members.md)): named groups of personal skills, personal agents and projects. `GET /v1/clusters` lists them and `GET /v1/clusters/{name}` shows one, with `id` and current `name` for each entry of `skills`, `agents` and `projects`. `POST /v1/clusters`, `POST /v1/clusters/{name}/rename` and `DELETE /v1/clusters/{name}` create, rename and delete. `POST /v1/clusters/{name}/members` and `/members/remove` take `items` of `name` and optional `kind`, and answer with `cluster`, `changed` and `unchanged`. A renamed member stays and a deleted one drops out. A name that fits more than one item is refused with `409` and problem type `cluster-item-ambiguous`, a project's skill or agent with `cluster-item-in-project`, both with `candidates`. An unknown cluster is `404` with `unknown-cluster`. |
| `memory-write` | `PUT /v1/memory/{projectId}/files` creates or edits one memory file of a project by its id, from no machine's folder, with `machineId`, `path`, `content` (base64) and `baseVersion`. Without `baseVersion` it creates, and a path present on any machine is refused with `409` and problem type `memory-file-exists`; a file deleted everywhere is created again. With `baseVersion` it edits, and a base that is not the current version is refused with `409` and problem type `stale-memory-version`; both carry `currentVersion`. Content already current answers `unchanged`. The written version is current until a machine's copy changes after it, and records its base, so a machine holding that base fast-forwards on its next pull. `memory-delete` adds the delete. |
| `skill-redacted-read` | `GET /v1/skills/{name}/files` takes `redacted=true`: `redacted` is `true`, each file is read as UTF-8 text with known secrets replaced by markers such as `[redacted:github-token]`, and its `size` and `sha256` describe the redacted bytes; `contentHash` is always the stored version's. A file that is not UTF-8 text has `binary: true` and empty `content`. A pull uses the stored bytes. |
| `memory-pulled-copies` | `POST /v1/memory/{projectId}/pulled` records which files one checkout took in a pull, with `machineId`, `project` (the checkout's facts, which name its folder as for a push) and `files`, each a `path` and the `version` downloaded. Each file answers `recorded`, `unchanged`, `notCurrent` (a newer version arrived since the download; nothing recorded) or `unknown`. The checkout then has a copy in the file listing, as if it had sent the file, so the listing names every machine that holds it. A read-only access token is refused. |
| `pushing-machine` | `POST /v1/skills`, `POST /v1/skills/bulk` and `POST /v1/agents` take an optional `machineId` form field, the id of the machine pushing (a project push's `project` machine stands in when it is absent); a malformed one is refused with `400`. A new version keeps it, and the skills and agents a session used credit a version pushed within the two-minute grace after the session only when it came from the session's machine, or names no machine. |
| `session-delete` | `DELETE /v1/transcripts/{harness}/{key}` deletes one of your sessions for good: the session, its subagents, their search entries and their stored content, answering `204`. A subagent's key is refused with `400`, and another user's session is `404`. A read-only access token is refused. The registry keeps only the session's key: registering the session or a subagent of it, or appending to it, is then refused with `410` and problem type `deleted-transcript`, and `POST /v1/transcripts/lookup` answers `deleted: true` for it (for a subagent, when the request gives its `parentKey`). A client treats such a session as done and never sends it again. |
| `memory-delete` | `DELETE /v1/memory/{projectId}/files?path=` deletes one memory file for every machine and touches no machine's file. By default its versions are kept: the file is `deletedEverywhere`, a pull stops writing it, search stops finding it, and `GET .../content?path=&version=` still reads each version. A push of content the file already had, from any machine, with or without a ledger, does not bring it back; new content, an edit or a create does. With `allVersions=true` every version is erased, with its search entries and the machines' copies; only the path, the numbers used and the SHA-256 of each erased content stay. A push of the path then answers `erased` for that file and records nothing, as does a push of any erased content after the file is created again. A create numbers after the erased versions; an edit is `404` with `unknown-memory-file`. The answer carries `change` (`deleted`, `erased` or `unchanged`) and `versions` (kept, or erased). The file listing carries `deletedAt` and `erased`. A read-only access token is refused. |
| `config-snapshots` | Machine snapshots ([ADR 0004](../architecture/decisions/0004-harness-configuration-snapshots-and-configurations.md)): `POST /v1/snapshots` with `machineId` (a registered machine of the caller), `harness` and `document` (format 1: `format`, `harness`, `entries` of `key`, `kind` and `value`; a file entry carries base64 `content`) answers `201` with the new `version`, or `200` `unchanged` when the entries are the same. `GET /v1/snapshots` lists them with machine name, operating system, `version`, `documentHash` and `entries`; `GET /v1/snapshots/{machineId}/content` reads one with `version` and `redacted`; `DELETE /v1/snapshots/{machineId}` drops one with its history and keeps the machine. An `env` value, an MCP server's `env` or `headers` value, and any string or file the secret patterns flag are refused with `400` and problem type `configuration-secret`, whose `secrets` name each entry `key` and pattern `type`, never the value. Over 1 MiB a file or 10 MiB a document is `413` `configuration-too-large`; an unknown snapshot is `404` `unknown-snapshot`. Read-only tokens may list and read. |

## Adding a capability

1. Add a `const` to `ApiCapabilities` with a doc comment saying what a client may rely on, and add it to
   `ApiCapabilities.All`.
2. Add its row to the table above.
3. In `test/Protostar.Registry.Acceptance/Features/Capabilities.feature`, add the name to both tables,
   and add a check that uses the feature to `CapabilitySteps`.
