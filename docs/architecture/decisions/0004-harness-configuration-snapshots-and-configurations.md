# 0004. Harness configuration: machine snapshots and named configurations, one module, one document format

- **Status:** Accepted 2026-12-16. Proposed 2026-12-13; the owner answered both open questions on 2026-12-13, question 1
  in registry#120 (ADR 0007) and question 2 on protostar-cli#215, recorded in "Owner decisions" below. Question 1 went
  further than the recommendation, and what shipped for it differs from the tool sketched here.
- **Date:** 2026-12-13
- **Issue:** voidprojectssoftware/protostar-cli#148 (spike 4.0 of epic protostar-cli#34). Decides the shape of
  protostar-cli#26 (4.1), #27 (4.2), #28 (4.3) and #149 (4.4), and of the stories filed with it: #212 (4.5, background
  backup), #213 (4.7, the versioning rules extracted), #214 (4.8, named configurations), #215 (4.9, a cluster's
  configuration), #216 (4.10, the agent surface) and #217 (4.11, plugins and marketplaces). 4.6 (#150) stays parked.

## Context

Epic E4 backs up each machine's Claude Code setup and lets it be compared and applied elsewhere. The spec and the
owner's answers are on protostar-cli#34. Three of them shape this record:

- **2026-12-10.** Each machine's setup is backed up as that machine's snapshot. Secret values are never sent: only
  their names are kept, and `protostar config secrets` fills in what a machine lacks. The home folder is stored as `~`.
  Anything else machine-specific is shown in the preview and never changed silently. Only the `mcpServers` entries of
  `~/.claude.json` are taken. Claude Code first, Codex later.
- **2026-12-12.** The snapshot also covers installed plugins and marketplaces (reinstalled, not copied),
  `keybindings.json`, the status line script, and custom commands and output styles.
- **2026-12-13.** Every machine's setup can differ and stays tied to its machine. Beside that, a **named configuration**
  (for example `global`) is a machine-independent setup. It can start as a copy of a snapshot, or be written by an agent
  that read every machine's snapshot and kept what should be standard. It can be added to a cluster, so
  `protostar sync CLUSTER` brings it with the cluster's skills and agents, or pulled on its own. The owner wants the same
  "an agent reads across machines and publishes a merged version" pattern for skills and memory.

What exists to build on, checked on `main` (registry f248f1b, CLI 677c9ba):

- **Two versioned single-noun modules,** Skills and Agents, with the same rules copied (ADR 0003): creator-only writes,
  idempotent re-push, `baseVersion` with stale refusal, numbering after a tombstone, rename and delete tombstones with
  their rename chains. A mechanical comparison (`Skill` against `Agent` with the noun swapped) still differs in 220 diff
  lines, nearly all of them the folder-versus-file difference; `SkillTombstone` against `AgentTombstone` differs in 25,
  and the two change services in 42.
- **Memory keeps per-machine copies** of each file (`MemoryFileCopy`), content-addressed versions, and a direct write
  that names no machine (`memory-write`). It is the only module where the registry knows what each machine holds.
- **Clusters** (ADR 0005) reference members by id in `ClusterMembers`, with one nullable column per kind and a check
  constraint. ADR 0005 names harness configuration as the next kind, "one more column".
- **Machines** are registered by a client-made id, with a name and an operating system (`Machine`). An access token is
  one machine (ADR 0006).
- **`SecretRedactor`** recognises secrets by shape. It lives in the registry; the CLI has no copy.
- **CLI ADR 0002** reserved `config list`, `show MACHINE`, `delete MACHINE`, `push` and `pull MACHINE`, with `diff` and
  `secrets` as `config`'s own verbs. It left `create`, `edit` and `rename` out because a snapshot is a copy of real
  files, and said the E4 spike could overturn that `sync` reports configuration as needing a decision.
- **CLI ADR 0001** makes the MCP server read-only by construction: "there is no write path to reach". Its tools today
  are `search`, `list_sessions`, `get_session`, `get_session_skills`, `get_session_agents`, `get_memory` and
  `get_agent`.
- **`protostar sync NAME`** remembers the cluster. Every later `sync`, `setup` and hook keeps to it, through
  `ClusterFilter`. Session history is always backed up, whatever the cluster.

## Decision

**Snapshots and named configurations are two kinds of thing that share one content format. Both live in one new
module, `Configurations/`, in each repo. A configuration is versioned like an agent, with the versioning rules
extracted from Skills and Agents first. A snapshot is versioned per machine with no names to manage. A cluster may hold
a configuration, and `sync CLUSTER` applies it after a preview.**

### Two kinds, not one

| | Snapshot | Configuration |
|---|---|---|
| What it is | What one machine has, as it is | A setup meant for any machine |
| Identity | (owner, machine, harness) | (owner, name, harness) |
| Who writes it | Only that machine, by `config push` or the hook | Anyone, by `config create` and `config edit` |
| Versions | Every change is a new version; no `baseVersion`, since one machine is the only writer | `baseVersion` with stale refusal, as agents |
| Rename | Never: it is named by its machine | Yes, with a tombstone, as agents |
| Delete | `config delete --machine M` drops the machine's snapshot and its history | `config delete NAME`, with a tombstone |
| In a cluster | No | Yes |

A snapshot could be modelled as a configuration that happens to be named after its machine. That was rejected:

- A machine is renamed when its host is, and two machines can share a host name. A name-keyed snapshot would fork or
  collide. Keyed by machine id, it cannot.
- A snapshot has exactly one writer, so stale refusal would only ever refuse the machine itself after a lost ledger.
- **A snapshot in a cluster would let one machine's every edit reach every machine that syncs the cluster,** without
  anyone choosing to publish it. The owner's words were that a snapshot "can be used as a new novel configuration": a
  copy. So `config create NAME --from-machine M` copies a snapshot into a configuration, and only a configuration
  joins a cluster.

### One content format

Both kinds hold a **configuration document**: a list of entries, each a key, a kind and a value. The same document is
what `config show --json` prints, what an agent writes to publish a configuration, and what diff and apply compare. It
is versioned by a `format` number so a later harness or entry kind can be added.

```json
{
  "format": 1,
  "harness": "claude-code",
  "entries": [
    { "key": "settings/model", "kind": "setting", "value": "opus" },
    { "key": "settings/env/EDITOR", "kind": "env", "heldBack": true },
    { "key": "hooks/PostToolUse/Edit|Write", "kind": "hook",
      "value": [ { "type": "command", "command": "~/.claude/hooks/format.sh" } ] },
    { "key": "mcp/github", "kind": "mcp-server",
      "value": { "command": "npx", "args": ["-y", "@modelcontextprotocol/server-github"],
                 "env": { "GITHUB_TOKEN": { "heldBack": true } } } },
    { "key": "file/CLAUDE.md", "kind": "file", "sha256": "...", "size": 4210 },
    { "key": "file/hooks/format.sh", "kind": "file", "sha256": "...", "size": 310, "executable": true },
    { "key": "marketplace/b-fac", "kind": "marketplace", "value": { "source": "github", "repo": "..." } },
    { "key": "plugin/b-fac@b-fac", "kind": "plugin", "value": { "version": "1.4.0" } }
  ]
}
```

The entries, from Claude Code's files:

| Entry | From | Rule |
|---|---|---|
| `settings/<top-level key>` | `~/.claude/settings.json` | One entry per top-level key, so `permissions` and `model` are compared and applied on their own. `hooks` and `env` are split further, below. |
| `settings/env/<NAME>` | the settings `env` block | Name only, always held back (the 2026-12-10 rule, `EDITOR` included). |
| `hooks/<event>/<matcher>` | the settings `hooks` block | One entry per event and matcher. **Protostar's own hooks are left out,** by the same test `install-hooks` uses to recognise them, so `setup` keeps managing them on each machine. |
| `mcp/<name>` | the `mcpServers` object of `~/.claude.json` | Every `env` value and every `headers` value is held back. A server that runs `protostar mcp` is left out, since `setup` registers it. |
| `mcp/<project id>/<name>` | `projects.<absolute folder>.mcpServers` of `~/.claude.json` (local scope, added by protostar-cli#229) | Keyed by the folder's registry project (ADR 0002), never its path, which differs between machines; the path is not sent. A folder the registry has no project for, or that is gone, is skipped and listed. Held back as `mcp/<name>`. Apply writes it with `claude mcp add-json --scope local` inside this machine's checkout of the project. |
| `file/<path>` | under `~/.claude/` | `CLAUDE.md`, `keybindings.json`, every `commands/**/*.md`, every `output-styles/**/*.md`, and any file under `~/.claude/` that a hook command or the status line command names. Text is stored as bytes, with its executable bit. A command naming something outside `~/.claude/` is kept as a command; the file it names is not taken. |
| `marketplace/<name>` | `~/.claude/plugins/known_marketplaces.json` | The `source` only. `installLocation` and `lastUpdated` are this machine's. A marketplace whose source is a local folder is kept, and flagged on apply. |
| `plugin/<name>@<marketplace>` | `~/.claude/plugins/installed_plugins.json` | User-scope installs only, with the version for information. `installPath` is this machine's. Which plugins are enabled is already `settings/enabledPlugins`. |

Never taken: the rest of `~/.claude.json` (of `projects`, only each folder's `mcpServers`), a repo's project-scope
`.mcp.json` (git has it), `~/.claude/mcp.json` (Claude Code does not read it; see below), `.credentials.json`, `settings.local.json`, `skills/` and `agents/` (their
own modules), `projects/`, `plugins/cache/`, history, sessions, caches and backups, and project-scope settings in
repos. Keys sort, so two documents with the same entries are the same bytes and hash the same.

### Secrets: names only, decided on the machine, checked again on arrival

- **The CLI holds values back before anything is sent.** A held-back value is replaced by `{ "heldBack": true }` in
  place, so its name and position survive. Held back always: every `env` value, in settings and in MCP servers, and
  every MCP `headers` value. Held back when flagged: any other string value, MCP `args` included, that the secret
  patterns match.
- **The CLI needs the patterns.** It gets its own copy of `SecretRedactor`'s pattern list, as data, with a test in
  each repo that pins the list of type names, so a pattern added to one side and not the other fails a build. A shared
  package was considered and rejected for now: the two repos release separately, and the fold into one repo
  (protostar-cli#151) would make it moot.
- **A file that matches a pattern is held back whole:** its key stays, with `heldBack: true` and the pattern's type,
  and no bytes. Apply never writes it and lists it. `config secrets` cannot fill it in and says to move the secret
  into an environment variable the script reads. Cutting the secret out of a script would leave a script that runs
  and does the wrong thing.
- **The registry checks every incoming value and file with `SecretRedactor`.** Anything flagged is refused with `400`
  and problem type `configuration-secret`, naming each entry and pattern type, never the value. The CLI should never
  trigger it. It exists so a client bug, an older client or an agent's hand-written document cannot store a secret.
- Reads still take `redacted=true` and the MCP tools always use it, as ADR 0001 requires of every text they return.
  The patterns grow, and content stored before a pattern existed must not come back unredacted.
- End-to-end encrypted values stay parked as 4.6 (protostar-cli#150).

### The home folder

- **On push** the CLI replaces this machine's home folder with `~` in every JSON string and every text file it sends,
  matched with either separator and, on Windows, ignoring case. Nothing else is rewritten.
- **On apply** a `~` that starts a path (`~/` or `~\`) in a setting, hook, MCP server or script becomes this machine's
  home. Markdown files (`CLAUDE.md`, commands, output styles) are written as stored, because `~` in prose is read by a
  model, not a shell.
- A literal `~/x` the user wrote comes back as `/home/me/x` and is stored as `~/x` again on the next push, so the stored
  form is stable and no difference appears.
- Anything else machine-shaped is **flagged in the preview and applied only by confirming it:** an absolute path
  outside home, a drive letter on a Linux machine, a `/` path on Windows, a `.sh` hook on Windows or a `.ps1` one
  elsewhere, a local-folder marketplace. The snapshot records the machine's operating system (from `Machine`), so a
  configuration made from a Linux snapshot can say where it came from.

### Applying: what a machine owns and what a configuration owns

Applying a snapshot (`config pull --machine M`) and applying a configuration (`config pull NAME`) are the same
operation over a document. It works entry by entry:

- An entry the document has and this machine does not: **added.**
- An entry both have, different: **changed**, unless it was changed here since this machine last applied this
  document. Then it is a conflict, shown with both values, and nothing is written for it without `--force` (ADR
  0002's one meaning of `--force`). Rule 1 of ADR 0002 holds: an unpushed local change is never overwritten by
  surprise.
- An entry this machine has and the document does not: **kept.** Except when this machine got it from an earlier
  version of the same configuration and has not changed it since: then the configuration owns it and it is removed.
  This is how a setting dropped from `global` leaves every machine, and how a machine's own extras survive.
- A held-back value: this machine's value is kept when it has one. Otherwise the key is written without a value, where
  the file allows it, and listed for `config secrets`.
- Flagged entries: listed; applied only when the preview's question is answered for them.

The CLI keeps an **apply ledger** in `~/.protostar/config-ledger.json`: for each applied document (machine or
configuration name, version), the hash of each entry as written. It is what tells "changed here since" from "came from
the configuration", and it is what the hook compares against to decide, with no network call, whether this machine's
snapshot changed.

**How it writes.** Settings: `~/.claude/settings.json` is read, changed key by key and written atomically, leaving
Protostar's hooks and every key the document does not name. MCP servers and plugins: through Claude Code's own CLI
(`claude mcp add-json --scope user`, `claude mcp remove --scope user`, `claude plugin marketplace add`,
`claude plugin install`), never by editing `~/.claude.json`, which a running Claude Code rewrites. When `claude` is not
on the path those entries are listed as not applied, with the commands to run. Files: written atomically, never outside
`~/.claude/`, with the executable bit restored.

### Clusters

- `ClusterMembers` gains a nullable `ConfigurationId` with `ON DELETE CASCADE`, the check constraint counts four
  columns, and `ClusterItemKind` gains `Configuration`. Exactly ADR 0005's "one more column". A rename keeps the
  member; a deleted configuration drops out.
- **One configuration per cluster** (owner, 2026-12-13: "per cluster there can only be one configuration"; question 2). Adding a
  second is refused with `409` and problem type `cluster-configuration-taken`, naming the one it has. A partial unique index
  on `ClusterMembers (ClusterId) WHERE ConfigurationId IS NOT NULL` holds it when two machines add different ones at once. Two would need a rule for which wins where they disagree,
  which is the merge policy nobody has asked for.
- `cluster add global --kind configuration`. A configuration and a skill can share a name; the existing
  `cluster-item-ambiguous` refusal covers it.

### What `sync` does with configuration

- **Every sync, with or without a cluster, pushes this machine's snapshot** unless the token is read-only. A snapshot is
  this machine's own record, like session history, so a cluster never filters it.
- **Only a sync that keeps to a cluster with a configuration applies one.** Plain `sync` with no cluster never applies
  anything: there is no one configuration that "everything" would mean.
- That sync computes the apply as `config pull NAME` would. Nothing to change: the step is done. Something to change:
  in a terminal, it shows the preview and asks, once, after the skills, agents and memory steps. `--yes` applies
  without asking, which is how a container does it. Without a terminal and without `--yes`, nothing is written, the
  step reports a decision with the command that settles it, and the sync exits `1`.
- This changes ADR 0002 rule 4 from "only `delete` and `config pull` ask" to "only `delete`, `config pull` and a sync
  that would change configuration ask", which ADR 0002 left to this spike.
- **Hooks never apply configuration.** The SessionEnd hook only pushes the snapshot when its hash changed (4.5).
  `setup` behaves as `sync`.

### Commands

`config` keeps ADR 0002's verbs. A bare name means a named configuration; a machine is always `--machine M` (a
machine's name or id, refused with the candidates when the name fits more than one). That makes every command
unambiguous without reserving names, and keeps "a configuration called `laptop`" and "the machine `laptop`" apart.

| Command | Does |
|---|---|
| `config push` | Sends this machine's snapshot. Unchanged sends nothing. |
| `config list [--json]` | Snapshots (machine, OS, version, when) and configurations (name, version, clusters), in two groups. |
| `config show NAME \| --machine M [--version N] [--json]` | One document, redacted. |
| `config diff A [B]` | Two of: `NAME`, `--machine M`, or this machine's files as they are now when B is left out. |
| `config pull NAME \| --machine M [--yes] [--force]` | Preview, question, apply. |
| `config secrets` | Walks through held-back values this machine lacks (4.4). |
| `config create NAME --from-machine M \| --from FILE \| --from -` | A new configuration from a snapshot or a document. No editor by default: a document is rarely typed by hand. |
| `config edit NAME [--from FILE \| -]` | ADR 0002's edit flow over the document: download, edit, push on the downloaded base. |
| `config rename OLD NEW`, `config delete NAME \| --machine M` | As for agents; delete asks. |

`create`, `edit` and `rename` were absent for `config` in ADR 0002 because a snapshot is a copy of real files. They
stay absent for snapshots and exist for configurations. CLI ADR 0002's table is updated by the story that adds them.

### The registry

- **`Configurations/`**, one module with two aggregates: `MachineSnapshot` (owner, machine id, harness, current version,
  versions) and `Configuration` (creator, name, harness, current version, versions, tombstones). Both versions hold a
  `ConfigurationDocument` value object (parsed, keys validated, format known) as `jsonb`, and file entries' bytes in a
  child table keyed by version and key. A file's bytes are stored once per version, as skills store theirs.
- **Size:** 1 MiB per file and 10 MiB per document, as a `ConfigurationSizePolicy`. A setup larger than that is almost
  certainly carrying something that should not be there.
- **Endpoints:** `/v1/snapshots` (`POST` push by `machineId` and `harness`, `GET` list, `GET /{machine}/content` with
  `version` and `redacted`, `DELETE /{machine}`) and `/v1/configurations` (`POST` push by name with `baseVersion`,
  `GET` list with `removed`, `GET /{name}/content`, `POST /{name}/rename`, `DELETE /{name}`). Pushes are JSON, file
  bytes base64 inside: the files are small text, and one JSON body is simpler for an agent-made document than
  multipart. Stale, deleted and renamed refusals use agents' field names with the noun changed
  (`stale-configuration-version`, `configuration-deleted`, `configuration-renamed`).
- **Read-only tokens:** list and content are marked `AllowReadOnlyTokens()`; everything else is not, and each is added
  to `AccessTokens.feature`'s table.
- **Machines:** a snapshot's `machineId` must be a registered machine of the caller's. Deleting a snapshot deletes no
  machine.

### The versioning core is extracted now, narrowly

ADR 0003 said the third caller with base versions, stale refusal and tombstones is where that core is extracted. A
named configuration is that caller. A snapshot is not: it has none of the three.

**Extracted, into `Common/Versioning/`:** the rules, as plain domain code with one contract-first test suite.

- `VersionLine.Decide(current number, current hash, new hash, base version, first number)` returning unchanged, stale
  (with the current number) or the next number. Today this is inline in `Skill.PushVersion` and `Agent.PushVersion`.
- The tombstone rules: whether a base version came from a removed item's copy (`Refuses`), following a rename chain
  (`FollowRename`) and a deleted target (`TargetDeleted`), and the first number a new item takes after a removed name.

**Not extracted:** entities, tables, EF configuration, services and endpoints. Skills and Agents keep their own
aggregates and call the shared rules, with no migration and no change on the wire. A generic base aggregate was
considered and rejected: it would put EF inheritance on two live tables to save a few dozen lines, and the services
differ in more than the noun (folder moves, project scope, multipart). The extraction is its own story, with no
behaviour change, and lands before the configuration aggregate is written.

### Capabilities

Each added by the story that ships it:

| Name | Story | A client may rely on |
|---|---|---|
| `config-snapshots` | 4.1 | Push, list, read (with `redacted`) and delete snapshots; the `configuration-secret` refusal. |
| `configurations` | 4.8 | Named configurations: push with `baseVersion`, list with `removed`, content, rename, delete, and the stale, deleted and renamed refusals. |
| `cluster-configurations` | 4.9 | A cluster member may be a configuration; `cluster-configuration-taken`. |

The CLI refuses a command by name when its capability is missing, as it does today.

### The agent surface

**Reading** is MCP tools, read-only, behind `config-snapshots` or `configurations`, always redacted:

- `list_config` lists snapshots (machine, OS, version, when) and configurations (name, version, clusters).
- `get_config` returns one document by `machine` or `name`, with `version`, held-back values as names.
- `diff_config` compares two of them, entry by entry, with the same classification as `config diff --json`.

The CLI has the same reads under `--json`, with the contract in the CLI's `docs/reference/json-output.md`.

**Publishing** is `config create NAME --from -` and `config edit NAME --from -`: an agent pipes in the document it
composed. The CLI normalises it as for a push (home folder, held-back values; a value given for a held-back key is
refused, not sent) and the registry checks it again. Whether the MCP server should also offer `publish_config` is
owner question 1. If yes, it is one tool that creates or versions a named configuration with `baseVersion`, and never
deletes, renames or applies anything to a machine.

**The same pattern for skills and memory,** as it stands:

| | Read every machine's version | Publish a merged version |
|---|---|---|
| Configuration | Yes, by design: one snapshot per machine. | `config create`/`edit --from -`. |
| Memory | Yes. `memory list --json` names which machines hold which version, and `memory show PATH --version N` reads each. MCP `get_memory` reads only the current version. | Yes. `memory edit PATH --from -` (`memory-write`); each machine fast-forwards on its next pull. |
| Agents | No. The registry holds one line of versions. A diverged copy is refused as stale at push and stays on its machine, so the registry never sees it. `get_agent` reads any version. | `agents edit NAME --from -`. |
| Skills | No, as agents. The MCP server has no skill read at all. | `skills edit NAME --from -`. |

So memory already works end to end through the CLI. For skills and agents, "read every machine's version" would need
the registry to keep a diverged copy instead of refusing it, which is a change to their push rules and is not proposed
here. A `get_skill` MCP tool, matching `get_agent`, is a small gap worth a story of its own.

## Consequences

- **Only new tables, plus one column.** `MachineSnapshots`, `Configurations`, their versions, files and tombstones, and
  `ClusterMembers.ConfigurationId`. No skill, agent or memory row changes. The extraction story changes code only.
- **The CLI carries a copy of the secret patterns.** A pattern added to the registry must be added to the CLI, and the
  pinned type list makes forgetting fail a build. Until both are released, the registry's backstop refuses what an
  older CLI let through, which the user sees as a named refusal, not a leak.
- **Apply needs Claude Code's CLI** for MCP servers and plugins. Without it, those entries are listed, not written.
- **A plugin is reinstalled at the marketplace's current version,** not the recorded one. The recorded version is
  shown in the diff.
- **Overlay, not replace.** A machine's own extras survive every apply. A machine that should match a configuration
  exactly has to drop its extras by hand; `config diff NAME` shows them.
- **`sync` can now ask a question,** once, and only with a cluster that has a configuration.
- **ADR 0001's read-only rule holds** unless the owner answers question 1 yes, in which case ADR 0001 is amended by the
  story that adds the tool, not silently.
- Codex is not covered. The document's `harness` field and the CLI's harness capability interfaces leave room for it.

## Options considered

- **One kind: a snapshot is a configuration named after its machine.** Rejected above: identity by host name, stale
  refusal with one writer, and a machine's edits reaching a cluster unchosen.
- **Two modules, `Snapshots/` and `Configurations/`.** Rejected: the document, its validation, the secret check, the
  size policy and the file storage are the same code. ADR 0003 split modules where the content differed; here only
  identity and versioning differ.
- **A whole-file copy** (`settings.json` as bytes). Rejected: a diff would be a text diff, Protostar's hooks and secret
  values would have to be cut out of bytes, and apply could not keep a machine's own extras.
- **Replace on apply** (remove whatever the document lacks). Rejected: applying `global` would delete every machine's
  own MCP servers. The ledger rule removes only what the configuration put there.
- **Applying on every sync, including plain `sync`.** Rejected: with no cluster there is no one configuration to apply.
- **Copying the versioning rules a third time.** Rejected: ADR 0003 set three callers as the point to extract, and the
  rules are small and pure enough to extract without touching tables.
- **A generic base aggregate for skills, agents and configurations.** Rejected above.
- **Secrets detected only by the registry.** Rejected: the 2026-12-10 rule is that values are never sent.

## Amendment 2026-12-13: local-scope MCP servers (protostar-cli#229)

Building 4.1 showed that on the owner's machine every MCP server was local scope, under
`projects.<absolute folder>.mcpServers` in `~/.claude.json`, so a snapshot of the top-level `mcpServers` alone backed up
none of them. They are now entries `mcp/<project id>/<name>`, the id being the folder's registry project, because a
project is the one identity the same checkout has on every machine. The CLI asks `POST /v1/projects/resolve` for each folder
that has such servers and sends nothing if it cannot. The registry needs no change: `mcp/` is already the key prefix of
`mcp-server` entries, and a server name holds no `/`, so `mcp/<name>` and `mcp/<project id>/<name>` never collide.

`~/.claude/mcp.json` was also seen. Nothing in Claude Code writes or reads it: the installed Claude Code (2.1.341 to
2.1.346) has no reference to that path, only to `~/.claude.json`, a project's `.mcp.json`, plugin `.mcp.json` files and
`managed-mcp.json`. On the dev machine it is a file tracked in the owner's dotfiles repo checked out as `~/.claude`, so
git already carries it between machines. It is not taken.

## Assumptions

- Claude Code's file layout is as observed on the dev machine on 2026-12-13: `settings.json` top-level keys
  (`env`, `permissions`, `model`, `hooks`, `statusLine`, `enabledPlugins`, `extraKnownMarketplaces` and others),
  `installed_plugins.json` (`plugins` keyed by `name@marketplace`, each with `scope`, `installPath`, `version`) and
  `known_marketplaces.json` (keyed by name, each with `source`, `installLocation`, `lastUpdated`). Story 4.1 records a
  fixture from a real machine and checks it against Claude Code's settings documentation.
- `claude mcp add-json`, `claude mcp remove`, `claude plugin marketplace add` and `claude plugin install` exist with
  user scope, as documented. Stories 4.3 and 4.11 check the exact flags before relying on them.
- `~/.claude/settings.local.json` is left out as machine-local. If Claude Code reads it as user settings, story 4.1
  says so and it is treated as one more source of `settings/` entries.

## Owner decisions

Both answered by the owner on 2026-12-13. The questions and the recommendations they answered are kept below under
"Open owner questions (as asked)". The text above them is the design as proposed; where what shipped differs, it is
recorded here and the text above is left as it was.

1. **The MCP server may publish a configuration: yes, against the recommendation.** The owner's answer is quoted in ADR
   0007 and recorded on registry#120 (epic E10): resources and their rules live in the registry, and the CLI and a
   registry-hosted MCP server are equal clients with feature parity, writes included. What shipped differs from the
   single `publish_config` tool sketched under "The agent surface":
   - There is no `publish_config`. The registry's `/mcp` endpoint serves `create_config` and `edit_config`, the second
     with `baseVersion` and refused as `stale-configuration-version` when it is behind (registry#131, story 10.7).
   - The sketch said the tool "never deletes, renames". The owner's answer to ADR 0007's question 2 put destructive
     tools in MCP too, so `rename_config`, `preview_delete_config` and `delete_config` also shipped. `delete_config`
     deletes a named configuration only when `confirm` is its full name, and a machine's snapshot only when `confirm`
     is its whole id (registry#134, story 10.11).
   - Nothing over MCP applies a configuration to a machine, as sketched (ADR 0007, owner decision 4). Apply stays in
     the CLI.
   - CLI ADR 0001 was not amended by the story that added the tool, as "Consequences" expected: it was superseded
     on 2026-12-14 by registry ADR 0007, with protostar-cli#226. The MCP server is now remote and read-only by token,
     not by construction.

   Evidence on main: `Configurations/Application/ConfigurationTools.cs`; `McpConfigurations.feature` (an agent
   publishes, edits, renames and deletes a configuration, and deletes a snapshot only by its whole id);
   `McpEndpoint.feature` (the eight configuration tools and their read, write or destructive classification).

2. **A cluster holds one configuration: yes, as recommended.** The owner, on protostar-cli#215: "Yes, ... per cluster
   there can only be one configuration." Built by story 4.9 (protostar-cli#215, closed 2026-12-14) as designed under
   "Clusters": a second configuration is refused with `409` and `cluster-configuration-taken`, naming the one the
   cluster carries, whether added alone or alongside the first; the partial unique index on
   `ClusterMembers (ClusterId) WHERE ConfigurationId IS NOT NULL` (migration `ClusterConfigurations`) holds it when two
   machines add different ones at once; a renamed configuration stays in its cluster and a deleted one leaves. No
   difference from the design was found. Evidence on main: `Clusters.feature` (the three configuration scenarios) and
   `McpClusters.feature` (the same refusal through MCP).

## Open owner questions (as asked)

**1. May the MCP server publish a configuration?**

CLI ADR 0001 makes the MCP server read-only by construction. The brief of 2026-12-13 asks that an agent can publish a
configuration through it.

*Recommended: no, for now.* Agents read through MCP and publish through `protostar config create NAME --from -`. An
agent in Claude Code can already run the CLI, and the read-only rule is what lets the MCP server be registered
everywhere without a second thought. If agents that have no shell must publish, add one tool, `publish_config`, that
creates or versions a named configuration with `baseVersion` and does nothing else, and amend ADR 0001 to say so. The
cost of "no": an agent without a shell can propose a configuration but not save it.

**2. May a cluster hold more than one configuration?**

*Recommended: one per cluster.* Two in one cluster need a rule for which wins where they disagree, and a cluster cannot
contain a cluster, so layering (`global` under `containers`) has no natural order. The cost: a cluster that needs a
variant of `global` gets its own configuration, made by `config create containers --from-machine` or by an agent from
`global`, and the two are kept apart by hand. If layering is wanted, the order could be the order they were added, but
that is a merge policy and deserves its own decision.

*Answered 2026-12-13, recorded on protostar-cli#215:* "Yes, ... per cluster there can only be one configuration." Built as one
by 4.9.
