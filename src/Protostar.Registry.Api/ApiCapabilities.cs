namespace Protostar.Registry.Api;

/// <summary>The features this registry build serves within API v1, advertised by name in <c>/v1/meta</c>'s <c>capabilities</c>.</summary>
/// <remarks>
/// <para>
/// The API major says which wire contract a client and registry share; a capability says which features added
/// within that major a registry has. A client checks for a name before using its feature, so a registry that lags
/// behind the CLI is met with "this registry does not support memory yet; upgrade it" rather than a bare 404.
/// </para>
/// <para>
/// The rule (AGENTS.md): a name is added in the same change that ships its feature, and is never removed or renamed
/// within v1. Names are stable, lowercase kebab-case. Each name's summary is what a client may rely on when the name
/// is present. <c>docs/reference/capabilities.md</c> lists them for readers who do not read C#.
/// </para>
/// </remarks>
internal static class ApiCapabilities
{
    /// <summary>
    /// Global skills: push one or many (<c>POST /v1/skills</c>, <c>/v1/skills/bulk</c>), list them
    /// (<c>GET /v1/skills</c>) with a content hash per skill, and download a version (<c>GET /v1/skills/{name}/files</c>).
    /// </summary>
    public const string Skills = "skills";

    /// <summary>
    /// A skill push may send <c>baseVersion</c>; one based on a version that is no longer current, with different
    /// content, is refused with <c>409</c> and problem type <c>stale-skill-version</c> carrying <c>currentVersion</c>.
    /// </summary>
    public const string StaleSkillPush = "stale-skill-push";

    /// <summary>
    /// Skills may belong to a project: a push sends the folder's facts in <c>project</c>, and reads take
    /// <c>projectId</c> or <c>includeProjects</c>. Project skills follow a folder when it is linked or unlinked.
    /// </summary>
    public const string ProjectSkills = "project-skills";

    /// <summary>A skill can be renamed in place, keeping its versions: <c>POST /v1/skills/{name}/rename</c>.</summary>
    public const string SkillRename = "skill-rename";

    /// <summary>A skill can be deleted with every version: <c>DELETE /v1/skills/{name}</c>.</summary>
    public const string SkillDelete = "skill-delete";

    /// <summary>
    /// Deleted and renamed skill names are remembered: the skill list carries <c>removed</c> and each skill's
    /// <c>firstVersion</c>, and a push from a copy of a removed skill is refused with <c>409</c> and problem type
    /// <c>skill-deleted</c> or <c>skill-renamed</c>.
    /// </summary>
    public const string SkillTombstones = "skill-tombstones";

    /// <summary>
    /// Each name in the skill list's <c>removed</c> carries <c>versions</c>: every version it had under that name, as
    /// <c>{version, contentHash}</c>, so a client can tell a copy it has no sync record of is a copy of the removed skill.
    /// </summary>
    public const string SkillTombstoneHashes = "skill-tombstone-hashes";

    /// <summary>
    /// Session backup: register machines (<c>/v1/machines</c>), register transcripts and append to them chunk by chunk,
    /// download them, read their parsed summaries, and list them.
    /// </summary>
    public const string Sessions = "sessions";

    /// <summary>Many transcripts' stored positions in one request: <c>POST /v1/transcripts/lookup</c>.</summary>
    public const string TranscriptLookup = "transcript-lookup";

    /// <summary>
    /// The transcript list takes <c>keyPrefix</c> (at least 4 characters) and returns the caller's transcripts whose key
    /// starts with it, ignoring case, up to <c>limit</c>; a shorter or malformed prefix is refused with <c>400</c>.
    /// </summary>
    public const string TranscriptPrefixLookup = "transcript-prefix-lookup";

    /// <summary>
    /// The skills a transcript used, with a session's subagents' included: <c>GET /v1/transcripts/{harness}/{key}/skills</c>.
    /// Each has <c>name</c>, <c>uses</c>, <c>firstUsedAt</c>, <c>lastUsedAt</c>, and, when it matched a registry skill,
    /// <c>skillId</c> and an inferred <c>version</c> (<c>versionInferred</c>); <c>deleted</c> marks a skill since deleted.
    /// </summary>
    public const string SessionSkills = "session-skills";

    /// <summary>
    /// A transcript download takes <c>redacted=true</c> and returns the content with known secrets replaced by markers,
    /// every JSON line still JSON.
    /// </summary>
    public const string RedactedRead = "redacted-read";

    /// <summary>
    /// Projects shared across machines (ADR 0002): sessions are filed under a project, and a folder can be resolved
    /// (<c>POST /v1/projects/resolve</c>), linked (<c>/link</c>) and unlinked (<c>/unlink</c>).
    /// </summary>
    public const string Projects = "projects";

    /// <summary>Memory backup: push a project's changed and deleted memory files (<c>POST /v1/memory</c>) and list what is kept.</summary>
    public const string Memory = "memory";

    /// <summary>A project's memory files can be downloaded with their bytes, for pull: <c>GET /v1/memory/{projectId}/content</c>.</summary>
    public const string MemoryContent = "memory-content";

    /// <summary>
    /// A pushed memory file may carry <c>baseVersion</c>, kept as the new version's base; content downloads carry each
    /// file's <c>history</c> of versions and bases, and <c>deletedOn</c>, the copies that deleted it.
    /// </summary>
    public const string MemoryBaseVersions = "memory-base-versions";

    /// <summary>Full-text search over the caller's sessions and memory, with secrets redacted: <c>GET /v1/search</c>.</summary>
    public const string Search = "search";

    /// <summary>
    /// A memory content download takes <c>redacted=true</c> and returns each file's content with known secrets replaced
    /// by markers, for reading memory as a person or an agent should.
    /// </summary>
    public const string MemoryRedactedRead = "memory-redacted-read";

    /// <summary>
    /// Custom agents (ADR 0003): push one agent file (<c>POST /v1/agents</c>) with <c>baseVersion</c> and <c>project</c> as for
    /// skills, refused with <c>409</c> and problem type <c>stale-agent-version</c>, <c>agent-deleted</c> or <c>agent-renamed</c>;
    /// list them with <c>removed</c> (<c>GET /v1/agents</c>); rename (<c>POST /v1/agents/{name}/rename</c>) and delete
    /// (<c>DELETE /v1/agents/{name}</c>). Project agents follow a folder when it is linked or unlinked (<c>movedAgents</c>).
    /// </summary>
    public const string Agents = "agents";

    /// <summary>
    /// One version of an agent can be downloaded with its file: <c>GET /v1/agents/{name}/content</c>, with <c>projectId</c>
    /// and <c>version</c> as for skills, and <c>redacted=true</c> for the file with known secrets replaced by markers.
    /// </summary>
    public const string AgentContent = "agent-content";

    /// <summary>
    /// The custom agents a transcript delegated to, with a session's subagents' included:
    /// <c>GET /v1/transcripts/{harness}/{key}/agents</c>. Only the caller's own agents are listed (project first, then
    /// personal); each has <c>name</c>, <c>uses</c>, <c>firstUsedAt</c>, <c>lastUsedAt</c>, <c>agentId</c>, <c>projectId</c>,
    /// an inferred <c>version</c> (<c>versionInferred</c>), and <c>deleted</c> for an agent since deleted.
    /// </summary>
    public const string SessionAgents = "session-agents";

    /// <summary>Search takes <c>kind=agent</c> and returns the caller's custom agents, with <c>name</c>, <c>version</c> and <c>description</c>, redacted.</summary>
    public const string AgentSearch = "agent-search";

    /// <summary>
    /// Each name in the agent list's <c>removed</c> carries <c>versions</c>: every version it had under that name, as
    /// <c>{version, contentHash}</c>, so a client can tell a copy it has no sync record of is a copy of the removed agent.
    /// </summary>
    public const string AgentTombstoneHashes = "agent-tombstone-hashes";

    /// <summary>
    /// Access tokens for machines without a browser (ADR 0006): create, list and revoke them (<c>/v1/access-tokens</c>), and
    /// send one as the bearer token of any other API request. <c>GET /v1/access-tokens/current</c> describes the one in use.
    /// A read-only one is refused with <c>403</c> and problem type <c>read-only-access-token</c> by anything that writes.
    /// </summary>
    public const string AccessTokens = "access-tokens";

    /// <summary>
    /// Clusters (ADR 0005): named groups of personal skills, personal agents and projects. List, show, create, rename and delete
    /// them (<c>/v1/clusters</c>), and add and remove members (<c>POST /v1/clusters/{name}/members</c>, <c>/members/remove</c>).
    /// </summary>
    public const string Clusters = "clusters";

    /// <summary>
    /// Create or edit one memory file by project id, from no machine's folder: <c>PUT /v1/memory/{projectId}/files</c> with
    /// <c>machineId</c>, <c>path</c>, <c>content</c> and <c>baseVersion</c>. A stale base is refused with <c>409</c> and problem type
    /// <c>stale-memory-version</c>, a create of a path in use with <c>memory-file-exists</c>, both carrying <c>currentVersion</c>.
    /// </summary>
    public const string MemoryWrite = "memory-write";

    /// <summary>
    /// A skill download takes <c>redacted=true</c> and returns each file with known secrets replaced by markers, for reading a
    /// skill as a person or an agent should; a file that is not UTF-8 text comes back empty with <c>binary: true</c>.
    /// </summary>
    public const string SkillRedactedRead = "skill-redacted-read";

    /// <summary>
    /// A pull can record which memory files a checkout took: <c>POST /v1/memory/{projectId}/pulled</c> with <c>machineId</c>,
    /// <c>project</c> and <c>files</c> (<c>path</c> and <c>version</c>). The checkout then has a copy in the file listing, as if it
    /// had sent the file; only a file's current version is recorded (<c>notCurrent</c> otherwise). Read-only tokens are refused.
    /// </summary>
    public const string MemoryPulledCopies = "memory-pulled-copies";

    /// <summary>
    /// Skill and agent pushes (<c>POST /v1/skills</c>, <c>/v1/skills/bulk</c>, <c>/v1/agents</c>) take an optional <c>machineId</c>
    /// form field, the pushing machine. A version keeps it, and a session's skills and agents credit a version pushed within the
    /// grace after the session only when it came from the session's machine or names none (registry#96).
    /// </summary>
    public const string PushingMachine = "pushing-machine";

    /// <summary>
    /// A session can be deleted for good: <c>DELETE /v1/transcripts/{harness}/{key}</c> removes it, its subagents, their search
    /// entries and their stored content, and answers <c>204</c>. A subagent's key is refused with <c>400</c>. The registry keeps
    /// only the key: registering the session or a subagent of it, or appending to it, is then refused with <c>410</c> and problem
    /// type <c>deleted-transcript</c>, and a lookup answers <c>deleted: true</c> (for a subagent, when it gives its <c>parentKey</c>).
    /// </summary>
    public const string SessionDelete = "session-delete";

    /// <summary>
    /// Delete one memory file for every machine: <c>DELETE /v1/memory/{projectId}/files?path=</c> keeps its versions (readable by
    /// number, no longer pulled or found, and a push of content it already had does not bring it back), and with
    /// <c>allVersions=true</c> erases every version, its search entries and its copies for good, after which a push of the path or of
    /// any erased content answers <c>erased</c> per file. The file listing carries <c>deletedAt</c> and <c>erased</c>.
    /// </summary>
    public const string MemoryDelete = "memory-delete";

    /// <summary>
    /// Machine snapshots (ADR 0004): <c>POST /v1/snapshots</c> records a registered machine's harness setup as a configuration document
    /// (format 1), a new version only when it changed; <c>GET /v1/snapshots</c> lists them; <c>GET /v1/snapshots/{machineId}/content</c>
    /// reads one with <c>version</c> and <c>redacted</c>; <c>DELETE /v1/snapshots/{machineId}</c> drops one. A value that is never stored
    /// is refused with 400 and problem type <c>configuration-secret</c>, naming each entry and pattern type.
    /// </summary>
    public const string ConfigSnapshots = "config-snapshots";

    /// <summary>
    /// A memory push (<c>POST /v1/memory</c>) takes <c>harnessFolder</c> (<c>harness</c> and <c>name</c>, the harness's own name for the
    /// memory folder). Without <c>project</c> it files the memory under a stand-in project for that folder on that machine, named
    /// <c>&lt;name&gt; (folder not found)</c>, the same one every time, and marked <c>standIn: true</c> in <c>GET /v1/memory</c>. With <c>project</c> as well, the folder is placed: the files of its
    /// stand-in move to the project the facts resolve to (a path that project already has keeps both histories in one file),
    /// this machine's copies are filed under the checkout, and the stand-in is deleted (ADR 0008).
    /// </summary>
    public const string MemoryStandIn = "memory-stand-in";

    /// <summary>
    /// The registry serves MCP at <c>/mcp</c> (ADR 0007): Streamable HTTP, protocol revision 2026-07-28, stateless. An access token is
    /// sent as <c>Authorization: Bearer</c>; <c>tools/list</c> names the tools, a read-only token may call only those marked
    /// <c>readOnlyHint</c>, and a failure is a tool result with <c>isError</c> carrying the registry's problem <c>type</c>.
    /// </summary>
    public const string McpEndpoint = "mcp-endpoint";

    /// <summary>
    /// Configuration diff (ADR 0004, ADR 0007): <c>POST /v1/snapshots/diff</c> compares two sides entry by entry and stores nothing.
    /// A side is a <c>machineId</c> with an optional <c>version</c> (a stored snapshot) or a <c>document</c> (that machine as it is
    /// now, checked as a push is). The answer counts <c>equal</c> entries and lists the rest with <c>change</c> <c>only-left</c>,
    /// <c>only-right</c> or <c>changed</c>, both entries redacted, a <c>textDiff</c> for small text files, and <c>machineSpecific</c>
    /// marks. Read-only tokens may diff.
    /// </summary>
    public const string ConfigDiff = "config-diff";

    /// <summary>
    /// An MCP client can sign in to <c>/mcp</c> with the browser (ADR 0007): <c>401</c> names the protected resource metadata
    /// (RFC 9728), the registry is the authorization server, the seeded public client <c>protostar-mcp</c> signs in with PKCE
    /// and a loopback redirect, and a token issued with <c>resource=&lt;registry&gt;/mcp</c> is accepted at <c>/mcp</c> and
    /// refused by the HTTP API. <c>registry:read</c> is the default scope; a write tool answers <c>403 insufficient_scope</c>
    /// with <c>scope="registry"</c>. A sign-in without <c>resource</c> is still refused at <c>/mcp</c>.
    /// </summary>
    public const string McpBrowserSignIn = "mcp-browser-sign-in";

    /// <summary>
    /// A client the registry did not seed signs in to <c>/mcp</c> by naming the <c>https</c> URL of its Client ID Metadata Document as
    /// its <c>client_id</c> (claude.ai does), and the user approves it on a consent page first (#135). The authorization server
    /// metadata lists <c>client_id_metadata_document_supported: true</c>, <c>token_endpoint_auth_methods_supported: ["none"]</c> and
    /// <c>code_challenge_methods_supported: ["S256"]</c>. <c>GET /v1/client-consents</c> lists the approved clients and
    /// <c>DELETE /v1/client-consents/{id}</c> revokes one and its tokens; the page <c>/client-consents</c> does both in a browser.
    /// </summary>
    public const string ClientConsents = "client-consents";

    /// <summary>
    /// Every memory file has an <c>id</c> that never changes while it exists (ADR 0009), in every memory answer: the file listing,
    /// the content download, push, write, delete and pulled outcomes. <c>GET</c>, <c>PUT</c> and <c>DELETE /v1/memories/{id}</c>
    /// read, write and delete one file by it, as the project and path routes do, and <c>GET /v1/memories?projectId=</c> lists a project's files. An id absorbed when a stand-in was replaced still
    /// finds the file it was taken into, which answers with its own <c>id</c>.
    /// </summary>
    public const string MemoryFileIds = "memory-file-ids";

    /// <summary>
    /// Named configurations (ADR 0004, protostar-cli#214): a harness setup under a name, such as <c>global</c>, that belongs to no
    /// machine. <c>POST /v1/configurations</c> with <c>name</c>, a required <c>baseVersion</c> (0 to create) and either a
    /// <c>document</c> or <c>fromMachine</c> (copy a stored snapshot) answers <c>201</c> or <c>200 unchanged</c>; a stale base is
    /// <c>409 stale-configuration-version</c> with <c>currentVersion</c>, and a base from a name deleted or renamed away is
    /// <c>409 configuration-deleted</c> or <c>configuration-renamed</c> with <c>lastVersion</c> and <c>renamedTo</c>.
    /// <c>GET /v1/configurations</c> lists them with <c>removed</c>; <c>GET /v1/configurations/{name}/content</c> reads one with
    /// <c>version</c> and <c>redacted</c>; <c>POST /v1/configurations/{name}/rename</c> and <c>DELETE /v1/configurations/{name}</c>
    /// leave tombstones. A diff side may be a <c>configuration</c>. Secrets are refused as for snapshots. Read-only tokens may list,
    /// read and diff.
    /// </summary>
    public const string Configurations = "configurations";

    /// <summary>
    /// Every delete says what it removes before it happens (registry#134): <c>GET .../delete-preview</c> for a skill, an agent, a
    /// memory file (with <c>allVersions</c>), a session and a cluster answers, changing nothing, what the matching <c>DELETE</c> would
    /// remove and what stays, and <c>confirm</c>, the item's full name, path or whole id. Read-only tokens may read it. The MCP
    /// endpoint serves the same facts as <c>preview_delete_*</c>, and <c>delete_*</c> deletes one item only when <c>confirm</c> names
    /// it in full, refusing a prefix with problem <c>delete-not-confirmed</c>.
    /// </summary>
    public const string DeletePreview = "delete-preview";
    /// Every skill has an <c>id</c> that never changes while it exists (ADR 0009): each skill in <c>GET /v1/skills</c>, the download,
    /// a push and a rename carry it. <c>GET /v1/skills/{id}</c> answers one skill as the list describes it, and with <c>content=true</c> (or
    /// <c>version</c>, optionally <c>redacted=true</c>) its files too; <c>POST /v1/skills/{id}/rename</c>, <c>GET /v1/skills/{id}/delete-preview</c> and <c>DELETE /v1/skills/{id}</c> rename, preview a delete of
    /// and delete it as the name routes do (<c>404</c> <c>unknown-skill</c> for an id you have no skill by). A rename and a move to another
    /// project keep the id; a new skill that takes a removed name gets its own.
    /// </summary>
    public const string SkillIds = "skill-ids";

    /// <summary>
    /// Every custom agent has an <c>id</c>, as <see cref="SkillIds"/> for skills: the list, the download, a push and a rename carry it, and
    /// <c>GET /v1/agents/{id}</c> (with <c>content=true</c> for its file), <c>POST /v1/agents/{id}/rename</c> and <c>DELETE /v1/agents/{id}</c>
    /// read, rename and delete one (<c>404</c> <c>unknown-agent</c> for an id you have no agent by).
    /// </summary>
    public const string AgentIds = "agent-ids";

    /// <summary>
    /// The registry answers how local copies of skills and agents stand against it (registry#132, ADR 0007): <c>POST /v1/sync-state</c> takes
    /// up to 1,000 copies of either kind, each its <c>kind</c>, <c>name</c>, <c>projectId</c>, <c>baseVersion</c> and <c>contentHash</c> (the registry's one
    /// content hash per kind, as the lists give it), optionally <c>folderProjectId</c>, and answers each with <c>state</c> (<c>upToDate</c>,
    /// <c>updateAvailable</c>, <c>edited</c>, <c>stale</c>, <c>removed</c>, <c>replaced</c>, <c>movedToProject</c>, <c>copyOfRemoved</c>,
    /// <c>notInRegistry</c>), <c>edited</c>, the item it is about, and <c>leftBehind</c> for a copy a link or unlink left in a folder. One rule for
    /// both kinds: a copy that is its base version with the manifest <c>name</c> set to the item's current name is unedited, and a folder
    /// project's own item is found ignoring case (the CLI compared agent names exactly). Read-only tokens may ask.
    /// </summary>
    public const string SyncState = "sync-state";

    /// <summary>
    /// Every project has a short name, unique among the owner's projects ignoring case, that a person chose and pushes never
    /// change (ADR 0010); the remote or folder it was seen from is its <c>origin</c>. <c>GET /v1/projects</c> lists projects,
    /// <c>GET /v1/projects/{project}</c> shows one and <c>PATCH /v1/projects/{project}</c> with <c>name</c> renames one, refusing a
    /// taken name with <c>409</c> <c>project-name-taken</c> naming the holder. A project is named by id, then name, then whole
    /// origin, here, in <c>POST /v1/projects/link</c> and in clusters; session, search and memory filters take a name too.
    /// </summary>
    public const string ProjectNames = "project-names";

    /// <summary>
    /// The versions of a skill, newest first: <c>GET /v1/skills/{name}/versions</c> with <c>projectId</c> as for downloads. Each entry
    /// has <c>change</c> (<c>created</c>, <c>edited</c>, <c>renamed</c> with <c>from</c> and <c>to</c>, or <c>deleted</c>), <c>version</c>,
    /// <c>at</c>, <c>contentHash</c>, <c>machine</c> (<c>id</c> and <c>name</c>) and <c>contentAvailable</c>; a version with it downloads
    /// by number from <c>/files</c>. A name deleted and not taken since answers <c>deleted: true</c> with what its tombstone kept.
    /// </summary>
    public const string SkillVersions = "skill-versions";

    /// <summary>The versions of an agent, newest first: <c>GET /v1/agents/{name}/versions</c>, answered as for <see cref="SkillVersions"/>; a version downloads from <c>/content</c>.</summary>
    public const string AgentVersions = "agent-versions";

    /// <summary>
    /// A cluster may carry a named configuration (ADR 0004, protostar-cli#215): a member's <c>kind</c> may be <c>configuration</c>, named
    /// by its name or id, and a cluster answers <c>configurations</c> beside <c>skills</c>, <c>agents</c> and <c>projects</c>. A cluster
    /// carries at most one: adding another is <c>409</c> with problem type <c>cluster-configuration-taken</c>, carrying <c>item</c> and the
    /// <c>configuration</c> it carries. A renamed configuration stays a member; a deleted one leaves. The MCP tools <c>add_to_cluster</c>
    /// and <c>remove_from_cluster</c> take the same kind.
    /// </summary>
    public const string ClusterConfigurations = "cluster-configurations";

    /// <summary>
    /// Linking a folder to a project carries its memory (registry#160): every memory file of a project that was the folder's alone,
    /// otherwise those no other folder holds. A file at a path the target already has is merged into the target's file by the
    /// stand-in rules (ADR 0008), and the moved file's id then reads it. The link answer lists <c>movedMemory</c> and
    /// <c>mergedMemory</c> (each <c>id</c> and <c>path</c>). An unlink moves no memory back. A pushed file may carry the <c>id</c>
    /// the client last synced it as; when that is not the file's own id (it was merged and renumbered), its <c>baseVersion</c> is
    /// ignored, as for a file new there.
    /// </summary>
    public const string MemoryFollowsLink = "memory-follows-link";

    /// <summary>
    /// <c>POST /v1/memories/{id}/move</c> moves one memory file to another project (<c>project</c>: id, name or whole origin, as ADR 0010 names one), optionally to a new
    /// <c>path</c>, keeping its id (registry#161); the MCP tool <c>move_memory</c> does the same. The file's copies stay behind with the
    /// old project's folders and its current version becomes the written one. A path the destination already has is refused
    /// (<c>409</c> <c>memory-path-taken</c>, with that file's <c>id</c>) unless <c>merge</c> is <c>true</c>, which merges by the ADR 0008
    /// rules; the moved id then reads the merged file.
    /// </summary>
    public const string MemoryMove = "memory-move";

    /// <summary>
    /// Every transcript has an <c>id</c> the registry gives it, apart from the harness's key (ADR 0009): each transcript in the list and in a
    /// transcript's detail, a known transcript in a lookup, a registration's and an append's answer, and the skills and agents answers carry
    /// it. <c>GET /v1/transcripts/{id}</c>, <c>.../content</c>, <c>.../skills</c>, <c>.../agents</c> and <c>DELETE /v1/transcripts/{id}</c> act
    /// as the harness-and-key routes do (<c>404</c> <c>unknown-transcript</c> for an id you have no transcript by). A registration from another
    /// machine and a move of its folder to another project keep it. The MCP session tools and the delete preview give it as <c>id</c>, with the
    /// harness's key as <c>key</c>, and the session tools take either as <c>id</c>, the registry's id first.
    /// </summary>
    public const string TranscriptIds = "transcript-ids";

    /// <summary>
    /// Every machine snapshot has an <c>id</c> of its own, not its machine's (ADR 0009): the list, a push and a read carry it.
    /// <c>GET /v1/snapshots/{id}</c> answers one (with <c>content=true</c> its document) and <c>DELETE /v1/snapshots/{id}</c> deletes it; that
    /// route still takes a machine id as before, with <c>harness</c>, or when the id is none of the caller's snapshots'. A diff side read from
    /// a stored snapshot names it as <c>snapshotId</c>.
    /// </summary>
    public const string SnapshotIds = "snapshot-ids";

    /// <summary>
    /// Every version a push stores records where it came from (ADR 0012): a <c>Protostar-Provenance</c> header on a push is read
    /// and kept, with the machine's name and operating system at push time, on each skill, agent and memory file version, each
    /// machine snapshot version and each transcript. Reads carry it as <c>provenance</c>: the version histories, skill and agent
    /// lists and reads (the current version's), memory file versions and content, snapshots, transcripts and search hits. A version stored
    /// before has only its machine id there. A push without the header still works and still records the machine's name and system.
    /// </summary>
    public const string VersionProvenance = "version-provenance";

    /// <summary>
    /// A rename can set the item's own <c>name:</c> line (registry#181, ADR 0007): <c>POST /v1/skills/{id or name}/rename</c> and
    /// <c>POST /v1/agents/{id or name}/rename</c> take <c>rewriteName: true</c>, and then also store the current version with its SKILL.md's or
    /// file's <c>name:</c> set to the new name, as the next version, in the rename's transaction; the answer adds <c>version</c> and
    /// <c>nameRewritten</c>. Without the field the rename and its answer are as before. The MCP <c>rename_skill</c> and <c>rename_agent</c>
    /// always do it.
    /// </summary>
    public const string RenameRewritesName = "rename-rewrites-name";

    /// <summary>
    /// One rule for what a skill or agent name means, for HTTP and MCP alike (registry#181, ADR 0005): <c>GET /v1/skills/lookup</c> and
    /// <c>GET /v1/agents/lookup</c> take <c>name</c> and the scopes to consider (<c>global</c> or <c>personal</c>, <c>project</c>, both, or
    /// neither for all) and answer the one item, or refuse a name in more than one of them with <c>409</c> and <c>candidates</c>
    /// (<c>id</c>, <c>name</c>, <c>projectId</c>, <c>project</c>, <c>version</c>), and none with <c>404</c> and the candidates in other
    /// scopes. The MCP tools refuse with the same type and <c>candidates</c>, and take <c>global</c> or <c>personal</c> with <c>project</c>.
    /// </summary>
    public const string NameLookup = "name-lookup";

    /// <summary>
    /// The registry serves what a new skill or agent starts from (registry#181, ADR 0007): <c>GET /v1/skills/template?name=</c> answers
    /// its files (SKILL.md) as text, <c>GET /v1/agents/template?name=</c> its file's <c>content</c>; a name that cannot name one is
    /// <c>400</c>. The MCP tools <c>get_skill_template</c> and <c>get_agent_template</c> answer the same.
    /// </summary>
    public const string CreateTemplates = "create-templates";

    /// <summary>
    /// The registry answers how a local copy of a memory file stands against its base (registry#133, ADR 0007):
    /// <c>POST /v1/memories/relations</c> takes <c>projectId</c> and <c>files</c> (up to 1,000, each <c>path</c>, <c>baseVersion</c> and
    /// optionally <c>id</c>, the file it synced as) and answers each, in order, with the file's <c>id</c>, <c>currentVersion</c>,
    /// <c>deletedEverywhere</c> and <c>relation</c>: <c>unchanged</c>, <c>buildsOn</c>, <c>older</c>, <c>parallel</c>,
    /// <c>notInRegistry</c> or <c>erased</c>, following each version's base back. Read-only tokens may ask.
    /// </summary>
    public const string MemoryBaseRelations = "memory-base-relations";

    /// <summary>
    /// One rule for a typed <c>project</c> argument (registry#133): <c>POST /v1/projects/lookup</c> with <c>project</c> (and
    /// <c>withMemory</c>) answers the project, or <c>409</c> <c>ambiguous-project</c> or <c>404</c> <c>unknown-project</c> with
    /// <c>candidates</c> of <c>{id, name, origin}</c>. The MCP tools that take a project, <c>list_sessions</c> and <c>search</c>
    /// included, resolve it by the same rule and refuse with the same types.
    /// </summary>
    public const string ProjectLookup = "project-lookup";

    /// <summary>
    /// <c>/v1/meta</c> carries <c>limits</c>: <c>memoryFileBytes</c>, <c>memoryFilesPerRequest</c>, <c>memoryRequestBytes</c>,
    /// <c>memoryPathLength</c> and <c>transcriptKeyPrefixMinLength</c>, the registry's own bounds (registry#133), and since registry#254
    /// <c>transcriptChunkBytes</c>, <c>skillRequestBytes</c> and <c>configurationRequestBytes</c>. The upload limits are settings a
    /// deployment may lower; a body over one is refused with <c>413</c> and a problem. A client reads a missing one as the old bound.
    /// </summary>
    public const string MetaLimits = "meta-limits";

    /// <summary>
    /// <c>GET /v1/memories/template?path=</c> answers <c>{path, text}</c>, what a new memory note starts from, and the MCP tool
    /// <c>get_memory_template</c> the same (registry#133). A path that cannot name a memory file is <c>400</c>.
    /// </summary>
    public const string MemoryTemplate = "memory-template";

    /// <summary>
    /// <c>GET /v1/clusters/{name}/coverage</c> answers every item a cluster covers, by id: its personal skills and agents, every
    /// skill and agent of its member projects (each with <c>via</c>, <c>member</c> or <c>project</c>), its projects and its
    /// configuration (registry#133). The MCP tool <c>get_cluster_coverage</c> answers the same.
    /// </summary>
    public const string ClusterCoverage = "cluster-coverage";

    /// <summary>
    /// A transcript chunk may be appended with <c>Content-Encoding: zstd</c> as well as <c>gzip</c> (registry#201); the 16 MiB
    /// bound and <c>X-Content-SHA256</c> apply to the uncompressed bytes as before. Any other encoding is refused with <c>400</c>.
    /// </summary>
    public const string ZstdChunkUpload = "zstd-chunk-upload";

    /// <summary>
    /// Every transcript the registry answers carries <c>storedBytes</c>, what its current revision takes in the object store
    /// compressed, beside <c>length</c>, its raw size (registry#201).
    /// </summary>
    public const string TranscriptStoredBytes = "transcript-stored-bytes";

    /// <summary>
    /// An append may send <c>Protostar-Session-Ended: true</c> on the last chunk of a session that ended, and the registry
    /// compacts the transcript's storage straight after, off the request (registry#201). A repeated signal, or one on a
    /// session with nothing to compact, is harmless; a value other than <c>true</c> or <c>false</c> is refused with <c>400</c>.
    /// </summary>
    public const string SessionEndedSignal = "session-ended-signal";

    /// <summary>
    /// <c>POST /v1/transcripts/{harness}/{key}/ended</c> says a transcript's session ended when no chunk is left to carry
    /// <c>Protostar-Session-Ended</c>, and the registry compacts it straight after, off the request (registry#221). It
    /// answers <c>204</c>, is idempotent, and answers <c>404</c> for a transcript the caller does not have.
    /// </summary>
    public const string SessionEndedEndpoint = "session-ended-endpoint";

    /// <summary>
    /// A skill's or agent's version list (<see cref="SkillVersions"/>, <see cref="AgentVersions"/>) has one entry per version
    /// (registry#215): a rename or delete is in the <c>events</c> of the version current then, each with <c>change</c>
    /// (<c>renamed</c> or <c>deleted</c>), <c>at</c>, and a rename's <c>from</c> and <c>to</c>. The version a rename stored to set the
    /// item's <c>name:</c> line has <c>change</c> <c>renamed</c> with <c>from</c> and <c>to</c>. A deleted item's list carries
    /// <c>deletedAt</c>. Before this a rename and a delete were entries of their own, with no <c>contentHash</c>. A rename takes an
    /// optional <c>machineId</c> and reads <c>Protostar-Provenance</c>, kept on the version a rewritten name stores, as a push does.
    /// </summary>
    public const string VersionEvents = "version-events";

    /// <summary>
    /// A request to <c>/mcp</c> may name the machine it comes from in the <c>Protostar-Machine</c> header (registry#206), one of
    /// the user's machines registered with <c>PUT /v1/machines/{machineId}</c>: what the request writes, and its provenance, are
    /// that machine's. Without it a browser sign-in writes as the machine named after its client, as before. A value that is not
    /// one of the user's machines is answered <c>400</c> with problem <c>unknown-machine</c>, and no tool runs.
    /// </summary>
    public const string McpMachine = "mcp-machine";

    /// <summary>
    /// <c>GET /v1/skills/lookup</c> and <c>GET /v1/agents/lookup</c> (and every MCP tool that finds a skill or agent by name) resolve their
    /// <c>project</c> by the project rule of <c>POST /v1/projects/lookup</c> (registry#200): an id, a whole short name, then text in a
    /// name or origin. Text that names none of the caller's projects is <c>404</c> <c>unknown-project</c>, text several share and none
    /// is named by is <c>409</c> <c>ambiguous-project</c>, each with <c>candidates</c> of <c>{id, name, origin}</c>. Before, the scope
    /// was every project with the text in its name.
    /// </summary>
    public const string NameLookupProjectRule = "name-lookup-project-rule";

    /// <summary>
    /// <c>GET /v1/secret-patterns</c> serves the secret patterns as data (protostar-cli#224, ADR 0007): <c>version</c>,
    /// <c>matchTimeoutMilliseconds</c> and <c>patterns</c>, in the order they run, each <c>type</c>, <c>regex</c> (.NET),
    /// <c>options</c> (<c>RegexOptions</c> names) and <c>secretGroup</c> (null for the whole match). They are the patterns the
    /// registry redacts reads with and checks every incoming configuration with, so a client that holds back what they match
    /// is never refused <c>configuration-secret</c>. <c>version</c> changes whenever a pattern does. Read-only tokens may ask.
    /// </summary>
    public const string SecretPatterns = "secret-patterns";

    /// <summary>
    /// Each file of a memory push (<c>POST /v1/memory</c>) may carry <c>writtenAt</c>, when its content was last written on the
    /// machine (registry#227). The version the push creates keeps it; <c>createdAt</c> stays when the registry stored it. A time more
    /// than five minutes after the registry's clock, or before the Unix epoch, is dropped; one up to five minutes after is kept as
    /// now. Every memory version answers <c>writtenAt</c>, falling back to <c>createdAt</c>: each version in a file listing, each
    /// file of a content download (<c>memories show</c>), and the <c>date</c> of a memory search hit, which also orders hits of
    /// equal rank. Content a file already has, a pull and a recorded copy never move it.
    /// </summary>
    public const string MemoryWrittenAt = "memory-written-at";

    /// <summary>
    /// The administrator's API (ADR 0021): <c>GET /v1/account</c> says who the token acts as and <c>isAdministrator</c>, for any token.
    /// <c>/v1/invites</c> (list, make with <c>forAdministrator</c>, revoke), <c>/v1/accounts</c> (list), <c>/v1/accounts/{id}/administrator</c>
    /// (<c>PUT</c> makes one, <c>DELETE</c> removes one, never the last: <c>409 last-administrator</c>) and
    /// <c>POST /v1/accounts/{id}/recovery-link</c> need the CLI's sign-in with the <c>registry:admin</c> scope, which only an administrator's
    /// account is given. Without the scope: <c>403 admin-scope-required</c> with <c>WWW-Authenticate: Bearer error="insufficient_scope"</c>;
    /// an account that is not an administrator's: <c>403 not-an-administrator</c>.
    /// </summary>
    public const string Administration = "administration";

    /// <summary>
    /// An administrator closes an account when somebody leaves, and opens it again (ADR 0022, registry#315): <c>PUT /v1/accounts/{id}/closed</c>
    /// closes it, never the last open administrator's (<c>409 last-administrator</c>), and <c>DELETE /v1/accounts/{id}/closed</c> opens it. Both
    /// need what the rest of <see cref="Administration"/> needs, and answer the account, which carries <c>closedAt</c> (<c>null</c> while open), as
    /// every account in <c>GET /v1/accounts</c> and <c>GET /v1/account</c> does. Nothing signs in to a closed account, and every token it holds is
    /// refused from its next request. <c>POST /v1/accounts/{id}/recovery-link</c> for a closed account: <c>409 account-closed</c>.
    /// </summary>
    public const string AccountClosing = "account-closing";

    /// <summary>
    /// A transcript chunk may end in the middle of a line (registry#343, ADR 0024), so a client may cut a file anywhere to fit
    /// <c>transcriptChunkBytes</c>, a line longer than one request included. The registry carries the unfinished line and parses
    /// it with the chunk that ends it; downloads give the bytes back as sent, and every summary, search entry and read sees
    /// whole lines only. Without this name, every chunk must end with a newline, as before; a chunk that does still works here.
    /// </summary>
    public const string MidLineChunks = "mid-line-chunks";

    /// <summary>
    /// The OTLP relay (registry#175): <c>POST /v1/telemetry/v1/traces</c> and <c>/v1/telemetry/v1/logs</c> take an OTLP/HTTP export request
    /// (<c>application/x-protobuf</c> or <c>application/json</c>, optionally gzip) from any signed-in caller, read-only access tokens included,
    /// answer <c>202</c> once it is queued, and forward it to the registry's own collector with <c>protostar.owner.id</c> and
    /// <c>protostar.machine.id</c> stamped on every resource from the credential (or a registered machine named in <c>Protostar-Machine</c>),
    /// replacing the request's own. A client points an OTLP exporter at <c>{registry}/v1/telemetry</c>. Refusals: <c>413</c>
    /// <c>telemetry-too-large</c>, <c>429</c> <c>telemetry-rate-limited</c> and <c>503</c> <c>telemetry-queue-full</c> (both with
    /// <c>Retry-After</c>), <c>415</c>, <c>400</c>. Listed only when the registry has an OTLP/HTTP endpoint; without one the routes answer
    /// <c>404</c>, as a signal the registry does not export itself does.
    /// </summary>
    public const string OtlpRelay = "otlp-relay";

    /// <summary>
    /// <c>/connect/userinfo</c> answers <c>is_administrator</c>, <c>true</c> or <c>false</c>: whether the signed-in account may invite others and
    /// administer the registry. The registry's first account is an administrator's unless <c>SignIn__FirstAccountIsAdministrator</c> is
    /// <c>false</c> (registry#321, ADR 0020), so a client that signs in to a new registry can say so.
    /// </summary>
    public const string UserInfoAdministrator = "userinfo-administrator";

    /// <summary>Every capability this build serves, in the order <c>/v1/meta</c> lists them.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Skills, StaleSkillPush, ProjectSkills, SkillRename, SkillDelete, SkillTombstones, SkillTombstoneHashes,
        Sessions, TranscriptLookup, TranscriptPrefixLookup, SessionSkills, RedactedRead,
        Projects,
        Memory, MemoryContent, MemoryBaseVersions,
        Search,
        MemoryRedactedRead,
        Agents, AgentContent, SessionAgents, AgentSearch, AgentTombstoneHashes,
        AccessTokens,
        Clusters,
        MemoryWrite,
        SkillRedactedRead,
        MemoryPulledCopies,
        PushingMachine,
        SessionDelete,
        MemoryDelete,
        ConfigSnapshots,
        MemoryStandIn,
        McpEndpoint,
        ConfigDiff,
        McpBrowserSignIn,
        ClientConsents,
        MemoryFileIds,
        Configurations,
        DeletePreview,
        SyncState,
        ProjectNames,
        SkillVersions, AgentVersions,
        ClusterConfigurations,
        MemoryFollowsLink,
        MemoryMove,
        SkillIds,
        AgentIds,
        TranscriptIds,
        SnapshotIds,
        VersionProvenance,
        RenameRewritesName, NameLookup, CreateTemplates,
        MemoryBaseRelations, ProjectLookup, MetaLimits, MemoryTemplate, ClusterCoverage,
        ZstdChunkUpload, TranscriptStoredBytes, SessionEndedSignal, SessionEndedEndpoint,
        VersionEvents, McpMachine, NameLookupProjectRule,
        SecretPatterns,
        MemoryWrittenAt,
        OtlpRelay,
        UserInfoAdministrator,
        Administration,
        AccountClosing,
        MidLineChunks,
    ];

    /// <summary>The capabilities this registry serves as configured: <see cref="All"/>, without <see cref="OtlpRelay"/> when it relays no telemetry.</summary>
    public static IReadOnlyList<string> Served(bool otlpRelay) =>
        otlpRelay ? All : All.Where(capability => capability != OtlpRelay).ToList();
}
