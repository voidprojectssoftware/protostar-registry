# 0007. Resources and their rules live in the registry; the CLI and a registry-hosted MCP server are equal clients

- **Status:** Accepted 2026-12-13. The direction is the owner's (#120); the owner answered the four questions on
  2026-12-13, recorded in #120 and in "Owner decisions" below. Question 3 went against the recommendation.
- **Date:** 2026-12-13
- **Issue:** #120 (epic E10). Supersedes CLI ADR 0001 (a local, read-only MCP server) once story 10.12 lands. Answers
  registry ADR 0004 open question 1 ("may the MCP server publish a configuration?") with yes. Replaces the sentence
  "The MCP server stays read-only (ADR 0001)" in CLI ADR 0002's consequences. Stories: see "Decomposition".

## Context

The owner, 2026-12-13, answering ADR 0004's question 1:

> "the MCP server is largely not being paid attention to in our development. It might be worth giving feature parity to
> the MCP server. The idea here being we have resources. And the MCP server and the CLI layer, those are just
> application layers for those resources. They should really be robust and stand on their own, regardless of the
> application layer, including the data model. We shouldn't be putting data model stuff in the CLI versus the MCP.
> Instead, that should be behind kind of the registry and those being application layers for interacting with the
> registry over the API layer. And the MCP server would be going obviously directly to the resources rather than the API
> layer of the registry."

What exists, checked on `main` (registry 9b25eea, CLI 677c9ba):

- **The MCP server is in the CLI.** `protostar mcp` is a stdio server on `ModelContextProtocol.Core` 2.3.1 with seven read
  tools (`search`, `list_sessions`, `get_session`, `get_session_skills`, `get_session_agents`, `get_memory`,
  `get_agent`). Each tool calls the registry's HTTP API through the CLI's clients, checks a capability in `/v1/meta`
  first, and shapes the result to at most 80,000 characters (CLI ADR 0001). It has no tool for skills, clusters,
  projects, machines or configuration, and no write.
- **The registry's application services already take the caller as an argument.** `ClusterService.CreateAsync(ownerId,
  ...)`, `AgentChangeService.DeleteAsync(creatorId, projectId, name, ...)`, `MemoryService.WriteAsync(ownerId,
  projectId, ...)`. Endpoints read the user from the token and call them. Nothing in a service reads `HttpContext`.
- **Read-only access is decided per endpoint.** ADR 0006's `registry-api` policy accepts `registry:read` only on an
  endpoint marked `AllowReadOnlyTokens()`, and `AccessTokens.feature` walks every endpoint. Nothing classifies anything
  that is not an endpoint.
- **The registry is its own OAuth server** (OpenIddict): code flow with PKCE and refresh tokens, one seeded public client
  `protostar-cli` with loopback redirects and implicit consent, scopes `openid profile email registry`. Access tokens are
  plain JWTs. **No audience or resource is set on them.** Registry access tokens (`protostar_pat_`, ADR 0006) are looked
  up by hash on every request.
- **`SecretRedactor`** lives in the registry and replaces each secret with `[redacted:<type>]`. Every MCP text today
  comes from a `redacted=true` read.
- **Rules live in both places.** The registry decides versions, stale refusals, tombstones, rename chains, clusters and
  redaction. The CLI decides a second layer on top: what a tombstone means for a local copy, how a memory conflict is
  named, how `MEMORY.md` is merged, which items a cluster covers on this machine, what `create` starts from, what a
  delete question says. The inventory below lists them.
- **In flight:** E4 (protostar-cli#34) under ADR 0004 is designed and partly filed (stories 4.1 to 4.11); E8 memory
  create, edit and delete (protostar-cli#164) and sessions delete (protostar-cli#166, registry PR #121, CLI PR #221)
  are being built. The owner answered ADR 0002 question 1 on 2026-12-13: a session can be deleted for good, with
  confirmation.

## Decision

**A resource and every rule about it is defined once, in the registry's domain and application services. The registry
hosts an MCP endpoint, `/mcp`, over Streamable HTTP, whose tools call those application services in process, exactly
as the HTTP endpoints do. The CLI is the other client, over the HTTP API. Both are thin. What only a machine can do (read
and write its own files, apply, hold secrets back before upload) stays in the CLI, and nothing else does. The CLI's
`protostar mcp` becomes a stdio proxy to `/mcp`.**

### The boundary: what stays on the machine

A server cannot see the machine. That is the whole test.

| Stays in the CLI, because only the machine can do it | Moves to (or stays in) the registry |
|---|---|
| Finding a harness's files: skills and agents folders, memory folders, transcripts, `settings.json`, plugins | What a skill, agent, memory file, session, cluster, project and configuration is, and which are valid |
| Reading local files and hashing them to see what changed since the last push | Version numbering, "unchanged", stale refusal, tombstones, rename chains, delete markers |
| Writing files: pull, install, apply a configuration, write a conflict copy | What a conflict is, what wins, what the conflict copy is called, how `MEMORY.md` lines merge |
| The ledgers in `~/.protostar/` as records of **what this machine wrote and read** | Anything a ledger caches about **registry** state that a second client would need to agree on |
| Git facts for project identity (ADR 0002 rule 5): the CLI gathers, the registry decides | Project resolution, linking, the stand-in project |
| Holding secret values back **before upload** (ADR 0004): every `env` value, every header, anything the patterns match | The patterns themselves, served to the CLI as data; the check again on arrival; redaction on every read |
| The home folder as `~` on push, and back on apply | Validating the stored document and its format version |
| The apply ledger and "changed here since this machine applied it" | Diffing two stored documents, entry by entry |
| Hooks, `install-hooks`, `setup`, `update`, the background push | Which items a cluster covers, expanded through its projects |
| Questions on a terminal, `--yes`, an editor, `$VISUAL` | What a delete removes (versions, clusters, subagents), so every client can say it |
| Resolving `.` (the current folder) to a project | Search, paging and result caps for agents |

One exception to "rules live in the registry" is deliberate: **secret redaction before upload happens on the machine**,
so a value never travels. The registry owns the patterns and checks again on arrival, so a client that skips the step
is refused, not trusted.

A rule that needs both (for example, apply needs the stored document, which the registry validates, and the local
files, which only the CLI sees) is split at that line: the registry answers "what is the document" and "how do two
documents differ"; the CLI answers "what is on this disk and what did I write".

### Inventory: rules in the CLI today and where each goes

Checked at CLI 677c9ba. Paths are under `protostar-cli/src/Protostar.Cli/`. "Stays" means machine-only; "Moves" names
the story.

**Already in the registry, and staying there:** version numbering, "unchanged", stale refusal, tombstones and rename
chains on push; secret redaction on every read (the CLI never redacts, and gates each read on its `redacted` capability);
search and its ranking; which custom agents a session used; project resolution and linking.

**Sync state that the CLI works out from registry data.** These decide what a local copy's relation to the registry
is. A second client deciding the same thing would have to copy them, and the skills and agents copies already disagree.

| Rule today | Where | Goes |
|---|---|---|
| Skills keep two hashes: a ledger hash and a recomputed `RegistryHash` the registry compares; agents and memory use plain SHA-256 | `Skills/SkillFileReader.cs` 51-85 | Moves (10.8): one content hash per kind, defined by the registry |
| `Classify`: up to date, update available, local changes, changed both, removed in registry, from (name, scope, base version, hash) against the list. Skills and agents differ on an unedited copy at the current version | `SkillPullService.cs` 620-635, `AgentPullService.cs` 239-257 | Moves (10.8): the registry answers the state for a (name, scope, base version, hash) |
| `RemovalOf`, `CopiesOf`, `StillInRegistry`: which removal a synced version belongs to, whether a name was reused, whether an unsynced copy is a deleted version | `Registry/IRegistryApi.cs` 44-61, `SkillPushService.cs` 218-224, 430-469, 555-575 | Moves (10.8) |
| Following a skill or agent moved to another project by downloading and comparing | `MovedSkillLedger.cs` 135-162, `MovedAgentLedger.cs` 51-58 | Moves (10.8): the registry says where a lineage is now |
| Linked-copy fate after link or unlink (`FateOf`); skills ignore case, agents do not | `LinkedSkillCopy.cs` 188-240, `LinkedAgentCopy.cs` 25-81, `Projects/ProjectService.cs` 163-220 | Moves (10.8) |
| A rename is completed by the client: skills download and re-push with the new `name:` line; agents rewrite `name:` on every install | `SkillChangeService.cs` 94-140, `AgentInstaller.cs` 79-88 | Moves (10.8): the registry rewrites the manifest as part of the rename |
| Name rules (`NameProblem`), the `--as` rule (which differs for a leading `.`), case-twin refusal, a tombstoned name stays reserved | `AgentEditService.cs` 391-396, `AgentPushService.cs` 573-588, `SkillPushService.cs` 703-779, `SkillPullService.cs` 681-729 | Moves (10.8): one rule set, enforced on push and create |
| A name that is both a personal and a project item: skills silently take the project one, agents refuse as ambiguous | `SkillChangeService.cs` 75-78, `AgentChangeService.cs` 85-96 | Moves (10.8): refuse with candidates, ADR 0005's rule that the registry never picks one |
| How many versions a delete removes (skills count `Version`, agents `Version - FirstVersion + 1`) | `SkillChangePresenter.cs`, `AgentChangePresenter.cs` 28-30 | Moves (10.11): the delete preview |
| Memory: whether a remote version builds on, equals, is older than or is parallel to this machine's base, walking `History` | `MemorySyncService.Pull.cs` 566-587 | Moves (10.9): the registry answers the relation for a base |
| Memory: the project filter (id exactly, else text in the name, one whole-name match wins), in four places | `MemorySyncService.List.cs` 171, `MemoryReader.cs` 150-162 | Moves (10.9): a `project` argument is resolved by the registry |
| Memory size and batch limits copied as constants ("the registry's own limit") | `MemorySyncService.cs` 150-158 | Moves (10.9): advertised in `/v1/meta` |
| Cluster: which items a cluster covers, expanded through member projects, matched to local items by name because lists carry no ids | `Clusters/ClusterFilter.cs` 40-144, `ClusterChoice.cs` 81-84, 245-298 | Split (10.9): membership with ids and "does item X pass cluster C" move; `LeftAlone` and `Mentioned` (this machine's choices) stay |
| Session prefix lookup paged on the client against a registry without `transcript-prefix-lookup` | `Sessions/SessionReader.cs` 108-196 | Moves with 10.2: the server does it; the fallback is deleted with the local MCP server |
| Subagent nesting in a read session; the 80,000 and 4,000 character caps; limits 1 to 100 | `SessionReader.cs` 296-298, `Mcp/HistoryTools.cs` 38-54 | Moves (10.2): the registry shapes MCP results |
| The smallest valid skill, agent and memory note that `create` starts from (ADR 0002) | E8 stories, not yet on `main` | Moves (10.8, 10.9): the registry serves the template |

**Machine-only, and staying in the CLI.**

| Rule today | Where |
|---|---|
| Which folders are never part of a skill when reading (`.git`, `node_modules`); the registry checks the same on push, so the definition is the registry's and the CLI only applies it while reading | `SkillFileReader.cs` 19-31 |
| Ledgers as records of what this machine holds: the base version of each copy, its local hash, dismissals (`DismissedHash`), refusals remembered so the hook makes no call | `~/.protostar/skill-ledger.json`, `agent-ledger.json`, `memory/`, `sessions/` |
| Duplicate local copies of one name in one scope (finding them; the invariant is the registry's) | `SkillPushService.cs` 137-141, `AgentPushService.cs` 107-111 |
| Pull and `--force` policy over local files; a local copy is never deleted; `dismiss` | `SkillPullService.cs` 224-501 |
| Memory: which project a memory folder belongs to, worktrees sharing a folder, racy-clean stat check | `MemorySyncService.cs` 292-443 |
| Memory conflict copies (`stem.from-<machine>.md`) and the `MEMORY.md` line-union merge; size warnings for what Claude Code loads | `MemoryIndex.cs`, `MemorySyncService.Pull.cs` 382-545 |
| Transcript chunking, tail hashing, revisions, retry marks, adopting the registry's position after a `409` | `SessionSyncService.cs` |
| Git facts for project identity | `Projects/ProjectFactsResolver.cs` |
| Installer safety (hash per file, no symlinks, no path outside the folder) | `SkillInstaller.cs`, `AgentInstaller.cs` |
| Hooks, throttles, locks, `setup`, `sync` ordering (push before pull, never `--force`) | `Capture/`, `Sync/`, `Setup/` |
| Delete questions on a terminal and `--yes` (the facts they show move to the preview) | `*ChangePresenter.cs` |
| `project: .` resolved to this folder's project | `Search/SearchService.cs`, `Clusters/ClusterService.cs` |

One CLI rule has no registry counterpart yet and a second client would need one: **merging `MEMORY.md`**. An agent
editing the index through `edit_memory` replaces lines against a base version like any other file, and the machines
merge by line on their next pull as they do today. No registry rule is added.

### The registry's MCP endpoint

**Transport.** Streamable HTTP at `/mcp`, protocol revision 2026-07-28: one endpoint that takes `POST`, each JSON-RPC
request its own request, a JSON or SSE response scoped to it, no protocol session and no `GET` stream ([Streamable
HTTP, 2026-07-28][sh]). Built on `ModelContextProtocol.AspNetCore` 2.x (`AddMcpServer().WithHttpTransport()`,
`MapMcp("/mcp")`), which implements 2026-07-28 and is stateless by default ([C# SDK v2.0][sdk2]); the CLI already pins
the 2.x core. Stateless suits the registry: any instance answers any request, and nothing about a conversation is kept
between calls. The server answers older clients as the SDK's backward compatibility allows; it adds nothing of its own
for them.

- **`Origin` is checked.** A request whose `Origin` header is present and is not the registry's own origin is refused
  with `403`, as the transport requires against DNS rebinding.
- **No server-to-client requests.** No tool needs sampling, roots or elicitation. (See the destructive tools for why a
  confirmation is an argument, not an elicitation.)

**Where the code lives.** A new `Mcp/` module holds the hosting, the caller, the read/write classification and the
result envelope. Each feature folder gets an `Application/<Feature>Tools.cs` next to its endpoints, and the tool is
thin in exactly the sense an endpoint is: map the arguments to a service call, shape the result. **A rule in a tool is
a defect, as a rule in an endpoint is.** Any rule that today sits in an endpoint handler (argument parsing that decides
something, project resolution by name, the choice between personal and project scope) moves into the application
service first, so both faces get it. This is story 10.1.

**The caller.** Endpoints and tools build the same `RegistryCaller` (user id, machine id when the token has one,
read-only or not) from the authenticated principal, and services take it where they now take a bare owner id. One
class, so the token rules of ADR 0006 hold for both faces.

**Every tool is classified read or write, and read-only fails closed.** A tool is marked readable
(`[ReadTool]` or the SDK's `ReadOnly = true` annotation, one of them, chosen by story 10.2) or it is a write. A read-only
token (`registry:read`) may call only readable tools; anything else is refused. As with endpoints, an acceptance
scenario lists every tool against a written classification and calls each write tool with a read-only token, so a new
tool cannot ship unclassified.

**Results.** One result is at most 80,000 characters of JSON (CLI ADR 0001's bound, under Claude Code's 25,000-token
default), with paging where a result can be long (`get_session` by message, lists by cursor). Paging moves server-side,
so a page of a long transcript becomes a range read instead of CLI ADR 0001's "re-read from the start". A failure is a
tool result with `isError` and the registry's problem type (the same kebab-case `type` the HTTP API returns, for example
`stale-agent-version`), so an agent and the CLI branch on one vocabulary. Every text a tool returns is redacted, as CLI
ADR 0001 required.

**Discovery.** `/v1/meta` gains one capability, `mcp-endpoint`. Tools themselves are discovered with `tools/list`, so a
new tool needs no capability of its own: the server knows what it supports.

### Signing in to `/mcp`

The registry is both the authorization server and the resource server. It follows the MCP authorization specification
([Authorization, 2026-07-28][auth]):

- **Protected Resource Metadata** (RFC 9728) at `/.well-known/oauth-protected-resource/mcp`, naming the registry's
  issuer as its authorization server and `registry:read` as `scopes_supported`. An unauthenticated request gets `401`
  with `WWW-Authenticate: Bearer resource_metadata="...", scope="registry:read"`. The SDK's `AddMcp` authentication
  extension serves the document and the challenge, and `AddAuthorizationFilters()` applies ASP.NET Core authorization to
  each tool ([HttpMcpServerBuilderExtensions][sdkauth]).
- **Two kinds of token are accepted, and nothing else.**
  1. **A registry access token** (ADR 0006), as `Authorization: Bearer`. This is the path for a container, for SSH, and
     for any client configured by hand: `claude mcp add --transport http protostar https://REGISTRY/mcp --header
     "Authorization: Bearer protostar_pat_..."` ([Claude Code MCP][cc]). A read-only token sees read tools only.
  2. **An OpenIddict access token whose audience is the MCP endpoint.** The specification requires the server to check
     that a token was issued for it (RFC 8707) and to accept no other token. The authorize handler copies the `resource`
     the client sends into the sign-in, and OpenIddict makes the access token's audience from it (see "Assumptions" for
     what OpenIddict does and does not do on its own). Today's tokens carry no audience, so `/mcp` refuses them with `401`, and the
     HTTP API keeps accepting them as it does now (changing that would sign every CLI out). **In the other direction, the
     HTTP API refuses a token that has an audience** (`401 invalid_token`, story 10.3): a token handed to an MCP client is
     good at `/mcp` and nowhere else. If story 10.12 wants one CLI sign-in for both, it adds the API as a second resource
     and widens this rule to "no audience, or the API's".
- **Scopes.** `registry:read` covers read tools; `registry` covers writes. A write tool called with a token that has only
  `registry:read` is answered `403` with `error="insufficient_scope", scope="registry"`, so an OAuth client can step up.
  The check runs in middleware on the `Mcp-Method` and `Mcp-Name` headers the transport requires, which the SDK has
  already matched against the body, so it can answer at the HTTP level.
- **Clients.** An MCP client needs a client id. The specification offers Client ID Metadata Documents (SHOULD),
  pre-registration, and Dynamic Client Registration (deprecated). Claude Code supports all three ([Claude Code
  MCP][cc]). OpenIddict ships neither CIMD nor DCR. Two steps:
  1. **First, a pre-registered public client, `protostar-mcp`,** seeded like `protostar-cli`, with loopback redirects
     and PKCE. `claude mcp add --transport http --client-id protostar-mcp protostar https://REGISTRY/mcp` signs in with
     the browser, as the CLI does. Since the user has only ever signed in to their own registry with their own clients,
     consent stays implicit for it.
  2. **Then, CIMD,** for clients beyond the ones the registry seeds (owner question 3: yes, claude.ai is one). A `client_id`
     that is an `https` URL is fetched (size and time limits, `https` only, no private addresses unless the
     operator allows them), its redirect URIs checked, and the user is shown a **consent page** naming the client and
     the scopes before any code is issued. Consent is new to the registry; today every client is first-party.
- **What claude.ai needs on top (story 10.13, not 10.3).** Checked 2026-12-14 against Anthropic's connector guide
  ([custom connectors][cai]): claude.ai signs in from Anthropic's cloud, so the registry must be reachable from the public
  internet on port 443; its redirect is `https://claude.ai/api/mcp/auth_callback`; it registers by CIMD ("Claude's OAuth
  client"), by DCR, or with a client id and secret the user types in; and it keeps users signed in only if the
  authorization server issues refresh tokens and lists `offline_access`. Story 10.3 already gives it the protected
  resource metadata, the authorization server metadata at both well-known paths, PKCE with S256, `iss` on the
  authorization response, `offline_access`, and audience-bound tokens. What it lacks is a client claude.ai can use: the
  seeded clients have loopback redirects only, and a seeded client with claude.ai's `https` redirect and implicit consent
  would be unsafe: anyone could start a claude.ai connector to someone else's registry and send its sign-in link to a
  user who is signed in there, and with no page asking that user, the code would go to the stranger's claude.ai session.
  Stopping that is the consent page's job. So claude.ai waited for CIMD and the consent page (10.13, below), and nothing in 10.3 had to change for it.
- **Which machine a browser sign-in writes as (story 10.3).** A write needs a machine (memory versions name one; #129). A
  sign-in for `/mcp` granted `registry` acts as a machine named after its OAuth client, registered at sign-in, whose id
  (`Machine.IdForClient`, an RFC 9562 version 8 id from the user and client id) goes into the token as `machine_id`, as an
  access token carries its own. Every Claude Code a user signs in with `protostar-mcp` is one machine, as containers sharing
  an access token are; claude.ai becomes its own once 10.13 gives it a client. A read-only sign-in registers none (ADR 0006).
  A request may name one of its user's registered machines instead, in the `Protostar-Machine` header (registry#206): the
  CLI's `protostar mcp` proxy signs in with the browser but has a machine of its own, which its HTTP API calls already name
  in their body, so its writes are that machine's and not `protostar-cli`'s. As ADR 0006 has it, the user may name any of
  their machines; a value that is not one of them is answered `400 unknown-machine`. A connector with no machine (claude.ai)
  sends none and writes as its client. A header was chosen over a machine claim requested at authorize because the CLI
  registers its machine lazily, possibly after sign-in, and a claim would fix one machine into every refreshed token.
- **No token passthrough.** The registry never forwards a token: tools call services in process.

### Clients the registry did not seed: metadata documents and the consent page (story 10.13)

Built in #135 (with #151), checked 2026-12-14 against Anthropic's connector guide ([Authentication for connectors][cauth])
and the MCP authorization specification ([Client Registration][creg], [Security Considerations][csec]).

**claude.ai needs CIMD, not DCR.** A custom connector identifies claude.ai by "Claude's OAuth client (CIMD)", by DCR, or by a
client id the user types in ([cai]). Anthropic's guide says Claude picks CIMD when the authorization server metadata lists both
`client_id_metadata_document_supported: true` and `none` in `token_endpoint_auth_methods_supported`, and otherwise falls back
to DCR ([cauth]). The registry lists both, so it needs no registration endpoint, and DCR stays rejected (below). Its client id
is `https://claude.ai/oauth/mcp-oauth-client-metadata`, whose document (fetched 2026-12-14) names `Claude`, the one redirect
`https://claude.ai/api/mcp/auth_callback`, the grants `authorization_code` and `refresh_token`, and `token_endpoint_auth_method`
`none`. Claude Code has its own document, `https://claude.ai/oauth/claude-code-client-metadata`, with loopback redirects, so a
Claude Code given no `--client-id` now signs in the same way and sees the page. The user-typed client id is not offered: the
registry has no way for a user to create a client, and a seeded client with claude.ai's redirect and no page is the attack
described above.

**How a client is known.** OpenIddict knows clients only from its applications table, and its codes, tokens and
authorizations refer to a row there. So when an authorization request's `client_id` is an `https` URL, a handler that runs
before OpenIddict looks the client up (`ClientMetadataDocumentClients`) fetches the document and writes it into that client's
row: public, PKCE, the code flow, explicit consent, `registry:read` and `registry`, the refresh grant if the document asks for
it, and the document's redirect URIs. OpenIddict's own checks then run unchanged: the redirect URI must equal one listed
(a loopback one with any port, RFC 8252, so Claude Code works), PKCE, scopes. There is one row per client URL, not one per
connection as DCR makes: claude.ai is one row for every user. The document is fetched only at the authorization endpoint, so a
client's users stay signed in while its server is down, and a changed document applies at the next sign-in.
`ClientMetadataDocuments:Enabled=false` turns all of this off.

**The document is the client's own word; two things in it are held to.** Its `client_id` must equal the URL exactly, and every
redirect URI must be `https` on the URL's own host or `http` on a loopback address (the specification: localhost or HTTPS).
So the host of the URL is who the client is, and a code can only go where that host says. A document asking for client
authentication, or not using the code flow, is refused: every client of this registry is public.

**Fetching is guarded** ([csec], draft section 6): `https` only; a path, no fragment, no user name, no dot segments; no
loopback, private, link-local, shared, multicast, documentation or reserved address, IPv4 or IPv6, including IPv6 forms that
carry such an IPv4 address (`PublicAddress`). A literal address is refused before anything is sent; a name is resolved in the
connect step and refused if any of its addresses is not public, so a name that changes between check and use (DNS rebinding)
cannot get through. No redirects, no proxy, at most 5 KiB, 5 seconds. A document is cached for its `max-age`, at most a day.
`ClientMetadataDocuments:AllowPrivateAddresses` lets an operator whose clients share a private network allow private
addresses. The user is told one plain reason; network details stay in the log.

**The consent page.** For a client with explicit consent (every client named by URL; the seeded ones keep implicit consent),
`/connect/authorize` issues nothing until the signed-in user has approved it. The page names the client by its host, shows the
name it gives itself as its own claim, says which account it signs in as, where the browser goes next (the redirect URI's host,
as the specification requires), what each scope allows, and for a client that is only ever sent to the user's computer, that
any program there could claim to be it. It cannot be framed and is not cached. Approve and Deny are a `POST` to
`/connect/authorize` with an antiforgery token bound to the user and to this sign-in of this browser: every cookie sign-in gets
a random session id, which the token carries (`BrowserSession`), so a token from another sign-in is refused and nothing is
approved. A denial sends `error=access_denied` to the client and no code. Such a client gets tokens for `/mcp` only: a sign-in
without `resource` is refused with `invalid_target`, so a third-party client never holds a token the HTTP API accepts.

**Remembered and revocable.** An approval is an OpenIddict permanent authorization for the user and the client, holding the
approved scopes, and the code and refresh tokens are tied to it. A later sign-in skips the page only when one approval covers
every scope asked for; asking for more (a read-only connector stepping up to `registry`) shows it again, and the new approval
keeps the earlier scopes. Revoking revokes the approval and every token issued under it, so the client cannot refresh, and
`/mcp` looks up the authorization behind an access token on each request, so its current access token is refused from the next
request rather than when it expires. Revoking is offered twice: `GET /v1/client-consents` and `DELETE /v1/client-consents/{id}`
for a signed-in client (not an access token, as for managing tokens), and the page `/client-consents` for the browser, where
Revoke is a `POST` with the same antiforgery token. A client acting as a machine is named after itself, `Claude (claude.ai)`.

**PKCE is S256 only (#151).** `plain` is no longer offered or accepted, for any client, and a challenge without a method
(which means plain) is refused. Claude Code, the CLI and claude.ai all send S256.

**What is not covered.** A metadata document says nothing a stranger cannot also say: a stranger's site can serve a document
calling itself "Claude". The page's answer is to lead with the host, and the user's job is to approve only what they started.
Rows for clients nobody approved stay in the applications table (one per URL that served a valid document); a cleanup can come
if that ever matters.

### Tools: parity with the CLI's verbs

Every verb in CLI ADR 0002's table that changes or reads the registry becomes a tool; the verbs that move bytes between
this machine and the registry (`push`, `pull`, `sync`, `dismiss`, `status`, `config secrets`, apply) do not, because
the server cannot see a machine. Names are `verb_noun`, matching today's tools.

| Resource | Read tools | Write tools | Destructive tools (owner question 2) |
|---|---|---|---|
| skills | `list_skills`, `get_skill` (a version, redacted, one file or the manifest) | `create_skill`, `edit_skill`, `rename_skill` | `delete_skill` |
| agents | `list_agents`, `get_agent` (exists) | `create_agent`, `edit_agent`, `rename_agent` | `delete_agent` |
| memory | `list_memory` (every project, which machines hold which version), `get_memory` (exists, gains `version`) | `create_memory`, `edit_memory` | `delete_memory` |
| sessions | `list_sessions`, `get_session`, `get_session_skills`, `get_session_agents` (exist) | none: a session is evidence (ADR 0002 (a)) | `delete_session` |
| clusters | `list_clusters`, `get_cluster` | `create_cluster`, `rename_cluster`, `add_to_cluster`, `remove_from_cluster` | `delete_cluster` |
| configuration | `list_config`, `get_config`, `diff_config` (story 4.10's three) | `create_config`, `edit_config`, `rename_config` (ADR 0004's `publish_config` is these) | `delete_config` (named or a machine's snapshot) |
| projects, machines | `list_projects`, `list_machines` | `link_project`, `unlink_project` | none |
| everything | `search` (exists) | | |

Annotations follow the class: read tools `readOnlyHint`, write tools not, destructive tools `destructiveHint`.
`idempotentHint` is set where the service already treats a repeat as `unchanged` (cluster membership, an unchanged
push).

**Writing without seeing a secret.** An agent reads through redacted tools, so it never has a secret value. A write
must not turn that into a loss:

- **`edit_*` takes replacements, not a whole file:** a list of `{ old_text, new_text }` and the `base_version` the agent
  read. The registry finds each `old_text` once in the **redacted** view of that version, refuses one that is missing,
  found twice, or overlaps a `[redacted:...]` span, and applies the replacements to the **stored** bytes. A secret the
  agent never saw survives the edit. `SecretRedactor` gains the ability to report its spans for this. A stale
  `base_version` is refused with the resource's stale problem, as a push is.
- **`create_*` and a whole-content edit refuse `[redacted:`** anywhere in the new text, with a problem naming the line.
  That text can only have come from a redacted read, and storing it would replace a value with its placeholder. A
  whole-content edit is allowed only when the base version has no redacted span.
- **Secrets in new content follow each resource's push rules.** A configuration refuses them (ADR 0004,
  `configuration-secret`); a skill, agent or memory file stores what it is given and redacts on read, as a CLI push
  does. A tool is not stricter or looser than the CLI.
- A skill is a folder: `create_skill` takes a list of files (path and text), `edit_skill` takes a `path` (default
  `SKILL.md`) with its replacements and carries every other file over, and a changed `name:` is refused and points at
  `rename_skill`, as `skills edit` does.

**Destructive tools, if the owner agrees** (question 2):

- One item per call. A required `confirm` argument must equal the item's full name (with its project for a project
  item), the memory file's full path, or the session's **full** id. A prefix is refused, as `--yes` with a short id is.
- The tool's description says it cannot be undone and what it removes. The result says what went, from the same delete
  preview the CLI's question uses (story 10.11).
- A confirmation is an argument rather than an elicitation (an input request the client must show the user) because
  clients differ in whether they support elicitation, and a confirmation that some clients skip is not one. An
  elicitation can be added later for clients that declare it.
- `--all-versions`, where a CLI delete has it, is a separate boolean argument that defaults to false, and is named in
  `confirm`'s description.

### The CLI's `protostar mcp`

**It becomes a stdio proxy to `/mcp`** (story 10.12):

- Against a registry that lists `mcp-endpoint`, it forwards `tools/list` and `tools/call` to `/mcp` with the CLI's
  stored session: a registry access token as it is, a browser sign-in with a token whose audience includes `/mcp` (the
  CLI's sign-in sends `resource` for the API and for `/mcp`; an older stored token is refreshed with it, or the user is
  told to sign in again).
- **It adds one local fact:** a `project` argument of `.` is resolved to this folder's project id before the call is
  forwarded, because the server cannot know the folder the agent runs in.
- Against an older registry, the current local server runs unchanged. It is deleted once the oldest registry the CLI
  supports has the endpoint.
- **`setup` keeps registering `protostar mcp`.** It needs no second sign-in, works over SSH with a stored token, and
  follows the CLI's registry choice. Registering `/mcp` directly (`claude mcp add --transport http`) is documented for
  machines without the CLI and for other clients.
- It gains no local tools (owner question 4). An agent that needs to pull, apply or push has a shell and runs the CLI.

CLI ADR 0001 is superseded by this record when story 10.12 lands: the server is remote, it writes, and "read-only by
construction" becomes "read-only by token". Its other rules (standard output is the protocol, redaction, failures as
tool errors, the result cap) carry over.

### What moves, and what in-flight work should leave for later

In-flight stories continue under ADR 0004 and ADR 0002 as written. Each item below is CLI-side logic they build that a
later E10 story moves, so their builders should keep it in one place and not spread it:

| In-flight | What it builds in the CLI that later moves | Moves in |
|---|---|---|
| 4.1 (protostar-cli#26) | A copied `SecretRedactor` pattern list with a test pinning the type names | 10.6: the CLI gets the patterns from the registry and caches them; the copy and the pin go |
| 4.2 (protostar-cli#27) | Entry-by-entry diff classification of two documents | 10.7: `diff_config` and `config diff` call one registry domain service; the CLI sends this machine's normalised document for the "as it is now" side |
| 4.3 (protostar-cli#28), 4.4 (#149), 4.5 (#212), 4.11 (#217) | Apply, the apply ledger, held-back values, the hook, plugin installs | Nothing: machine-only |
| 4.8 (protostar-cli#214) | `config create --from` normalisation that is not machine-specific (key sort, format check) | Registry validates it already; the CLI keeps only `~` and hold-back |
| 4.9 (protostar-cli#215) | Which configuration a cluster carries, read by `sync` | 10.9: the registry answers what a cluster covers |
| 4.10 (protostar-cli#216) | The `list_config`, `get_config`, `diff_config` tools in the CLI's server | **Do not build them in the CLI.** They are built as registry tools in 10.7; #216 keeps its `--json` and how-to parts |
| 8.3 (protostar-cli#164) | `memory create`, `edit`, `delete`; the template a new note starts from | 10.4 (`create_memory`, `edit_memory`) and 10.11 (delete preview); the template moves to the registry with 10.9 |
| 8.5 (protostar-cli#166, registry #121, CLI #221) | The delete question's facts (title, subagents, size) gathered by the CLI | 10.11: the registry's delete preview answers them for both clients |
| E8 skills and agents `create` and `edit` (ADR 0002) | The smallest valid skill and agent files, the "changed `name:` is refused" rule | 10.8: the template is the registry's; the name check is already a registry rule on push and is enforced there for both |

## Decomposition

Stories filed with this record, as sub-issues of #120. "Depends on" is the order they must land.

| Story | Issue | What | Depends on |
|---|---|---|---|
| 10.1 | #126 | Every rule sits behind an application service; one `RegistryCaller` for endpoints and tools (enabler) | nothing |
| 10.2 | #127 | `/mcp` over Streamable HTTP, registry access tokens, read/write classification failing closed, the seven existing read tools ported, `mcp-endpoint` | 10.1 |
| 10.3 | #128 | Sign in from Claude Code: Protected Resource Metadata, audience-bound OpenIddict tokens, the `protostar-mcp` client, scope step-up | 10.2 |
| 10.4 | #129 | Skills, agents and memory tools, with edits applied to stored bytes | 10.2 |
| 10.5 | #130 | Cluster, project and machine tools | 10.2 |
| 10.6 | protostar-cli#224 | The registry serves the secret patterns; the CLI caches them instead of a copy (changes 4.1) | nothing |
| 10.7 | #131 | Configuration tools and one registry diff service (replaces 4.10's MCP part) | 10.2, protostar-cli#214 (4.8) |
| 10.8 | #132 | The registry answers a skill or agent copy's sync state, rewrites `name:` on rename, one name and ambiguity rule, templates (enabler) | 10.1 |
| 10.9 | #133 | The registry answers memory's base relation, project filters, limits and what a cluster covers (enabler) | 10.1 |
| 10.10 | protostar-cli#225 | The CLI asks instead of deciding, and deletes its copies of those rules (enabler) | 10.8, 10.9 |
| 10.11 | #134 | A delete preview for every resource; destructive tools with `confirm` | 10.4, 10.5 |
| 10.12 | protostar-cli#226 | `protostar mcp` becomes a proxy to `/mcp`; CLI ADR 0001 superseded | 10.3 |
| 10.13 | #135 | CIMD and a consent page, built as "Clients the registry did not seed" describes (claude.ai is a target client, owner question 3) | 10.3 |

10.2 to 10.5 give agents parity; 10.8 to 10.10 move the rules; 10.6, 10.7 and 10.11 are where E4 and E8 meet E10.

## Consequences

- **The registry gains a second face and a second dependency,** `ModelContextProtocol.AspNetCore` 2.x. Removing it means
  deleting `Mcp/` and each feature's `*Tools.cs`; no service changes.
- **The CLI gets smaller over time.** Each moved rule deletes CLI code and adds a registry service method the CLI calls.
  A CLI that is older than a moved rule keeps its own copy until it updates, and the registry's check refuses anything
  the old rule lets through.
- **A new kind of client may hold a token for the registry.** Audience-bound tokens, explicit consent for any client
  that is not seeded, and read-only by default (`scopes_supported` is `registry:read`) keep that narrow.
- **Writes by agents are real writes.** An agent with a read-write token can now change and, if the owner agrees,
  delete what the user can. The protections are the ones the HTTP API has (creator-only, stale refusal, tombstones,
  confirmation by full name) plus the redaction guards above. Read-only tokens stay the way to hand an agent nothing
  it can break.
- **ADR 0004 question 1 is answered yes**, with `create_config` and `edit_config` instead of one `publish_config`, and
  apply stays in the CLI.
- **Two vocabularies of error codes become one** for agents: tools return the registry's problem types. The CLI's
  `--json` error codes are unchanged.
- **The acceptance suite gains an MCP client.** Scenarios drive `/mcp` over HTTP with the SDK's client against the
  in-process host, signed in exactly as today.

## Options considered

- **The registry's MCP server calls its own HTTP API.** One code path through HTTP, and tools could live anywhere.
  Rejected by the owner's direction and on its merits: a loopback HTTP call adds a second authentication, a second
  serialisation and a second set of error mappings for nothing, and still leaves the rules where they are.
- **Keep the MCP server in the CLI and give it write tools.** Smallest change. Rejected: it makes the CLI the place
  rules live for agents too, which is what the owner asked to undo, and it cannot serve an agent with no CLI (claude.ai,
  a hosted agent).
- **A shared .NET library of rules used by both the CLI and the registry.** Rejected: two release trains (until the
  monorepo, protostar-cli#151), and a rule in a library the client runs can still be skipped by any other client. A
  rule the registry enforces cannot.
- **Retire `protostar mcp` at once.** Rejected: every machine set up today has it registered, and the proxy costs one
  small class while saving every user a second sign-in.
- **Destructive tools confirmed by elicitation only.** Rejected above: client support varies.
- **Whole-file edits through MCP.** Rejected: an agent only ever sees redacted text, so a whole-file write would replace
  secrets with their placeholders.
- **Dynamic Client Registration.** Rejected: deprecated in 2026-07-28 in favour of CIMD, and it leaves a registration
  row behind for every client that ever asked. Checked again for 10.13: claude.ai uses CIMD when the metadata lists it with
  `none`, so DCR would add a second way in for no client that needs it ([cauth]).

## Assumptions

- The 2026-07-28 revision is current ([Versioning][ver]) and `ModelContextProtocol.AspNetCore` 2.x implements it with
  stateless HTTP by default ([C# SDK v2.0][sdk2]). Story 10.2 pins the version and checks the authentication extension
  against it.
- OpenIddict can set an access token's audience from the `resource` parameter of RFC 8707 and validate it at `/mcp`.
  Checked by story 10.3 in OpenIddict 7.5.0, the version in use. OpenIddict reads and validates `resource` (an absolute
  URI without a fragment; registered with `RegisterResources` and permitted to the client, unless those checks are turned
  off) and writes the access token's `aud` from the sign-in's resources (`PrepareAccessTokenPrincipal`). It does **not**
  copy the request's `resource` into the sign-in: the authorize handler calls `SetResources(request.GetResources())`. It
  also does not check that a token request's `resource` is one the code was issued for; the token handler does
  (`invalid_target`). Because the resource is the registry's own origin plus `/mcp`, known only per request (any port,
  behind a proxy), the registry turns off OpenIddict's fixed list and permission checks and accepts exactly that one
  resource itself. Validation at `/mcp` checks `aud` in `McpTokenHandler`, not with OpenIddict's `AddAudiences`, which
  would apply to the HTTP API too.
- Claude Code accepts a pre-registered client id (`--client-id`) and a fixed or loopback callback, and discovers CIMD
  on its own ([Claude Code MCP][cc]). Checked by story 10.3 with Claude Code 2.1.346: it follows the `401` to the
  metadata, signs in as `protostar-mcp` on `http://localhost:<port>/callback` with S256 and
  `resource=<registry>/mcp`, asks for the challenge's scope plus `offline_access`, and honours `oauth.scopes`.
  claude.ai's needs are under "Signing in to `/mcp`".
- A session's transcript can be read by range from the object store, so a page of `get_session` need not re-read from
  the start. If not, the server keeps CLI ADR 0001's re-read.

## Owner decisions

All four answered by the owner on 2026-12-13, in chat, recorded by the orchestrator in #120. The questions and the
recommendations they answered are kept below under "Open owner questions (as asked)".

1. **The reading of #120 is confirmed, and the machine side of the boundary is named "harness translation".** The
   owner: "yes, you are correct. The exception to that is the translation happens in the CLI for the given harness. So
   right now we just have Claude, so the CLI is responsible for taking that into the resources as described by the
   registry." So what stays in the CLI is **harness translation**: the CLI turns a harness's files (Claude Code today)
   into the registry's resource shapes and back. Redaction before upload is part of that translation. The left column
   of "The boundary: what stays on the machine" is harness translation.
2. **Destructive tools belong in MCP: yes.** The owner: "the agents can delete through the MCP as well." Story 10.11
   (#134) builds them as recommended, with a `confirm` naming the item in full.
3. **Clients: not only the seeded one. This goes against the recommendation** (the seeded `protostar-mcp` client only,
   CIMD parked). The owner: "The point of the MCP server is that things such as claude.ai that don't have access to the
   CLI tool could use them. So yes, we want them to be able to use it." Consequences: story 10.13 (#135, connect any MCP
   client, with a consent page) is no longer parked; claude.ai as a connector is a target client; and story 10.3
   (#128)'s sign-in design must work for it. The tradeoff, a consent page and client registration to build and
   secure, is seen and accepted.
4. **No machine-acting tools in the CLI's proxy: agreed**, as recommended.

## Open owner questions (as asked)

**1. Is the orchestrator's reading of #120 right?** Resources and rules in the registry; the MCP server moves into the
registry as a remote endpoint; feature parity including writes.

*Recommended: yes, as written here,* with the one exception for redaction before upload. Nothing below is built until
this is confirmed.

**2. Do destructive actions (deletes, `--all-versions`) belong in MCP too?**

*Recommended: yes, with a required `confirm` naming the item in full,* one item per call. An agent cannot answer a
question on a terminal, and an agent told "delete the old skill" that cannot do it will tell the user to run the
command, which is the same action with one more step. The cost: a model that has been misled by text it read could
delete something, which a `confirm` argument it can also fill in does not stop. A read-only token is the protection for
an agent that should not delete. The alternative is no destructive tools, which keeps today's safety and breaks
parity in exactly one column.

**3. Which MCP clients may sign in?**

*Recommended: start with the seeded `protostar-mcp` client only (story 10.3), and add CIMD with a consent page only when
a client the owner uses needs it (story 10.13, parked until asked).* Any CIMD client means anyone's app can ask a user
for a token to their registry, with the consent page as the only gate. A registry access token already covers every
client that takes a header.

**4. Does the CLI's proxy add tools that act on this machine** (pull, apply a configuration, push)?

*Recommended: no.* They are not resource operations, and an agent that can use them has a shell and can run the CLI,
which asks the questions those commands need. The cost: an MCP-only client on a machine cannot apply a configuration
there.

## Sources

[ver]: https://modelcontextprotocol.io/specification/versioning
[sh]: https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http
[auth]: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization
[sdk2]: https://devblogs.microsoft.com/dotnet/announcing-v20-of-the-official-mcp-csharp-sdk/
[sdkauth]: https://csharp.sdk.modelcontextprotocol.io/v2/api/Microsoft.Extensions.DependencyInjection.HttpMcpServerBuilderExtensions.html
[cc]: https://code.claude.com/docs/en/mcp
[cai]: https://support.claude.com/en/articles/11175166-getting-started-with-custom-connectors-using-remote-mcp
[cauth]: https://claude.com/docs/connectors/building/authentication
[creg]: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/client-registration
[csec]: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/security-considerations

- MCP specification, [Versioning][ver]: the current revision is 2026-07-28; per-request version, no handshake.
- MCP specification 2026-07-28, [Streamable HTTP][sh]: one `POST` endpoint, no protocol sessions, `Origin` MUST be
  validated, `MCP-Protocol-Version`, `Mcp-Method` and `Mcp-Name` headers.
- MCP specification 2026-07-28, [Authorization][auth]: Protected Resource Metadata MUST, audience validation MUST,
  `resource` parameter, scope challenges and step-up, CIMD SHOULD, DCR deprecated, no token passthrough.
- [Announcing v2.0 of the official MCP C# SDK][sdk2] (2026-07-28): `ModelContextProtocol.AspNetCore`,
  `WithHttpTransport()` stateless by default, `MapMcp()`, MRTR in place of server-initiated elicitation.
- C# SDK API, [HttpMcpServerBuilderExtensions][sdkauth]: `AddAuthorizationFilters()` for `[Authorize]` on tools.
- Claude Code, [Connect Claude Code to tools via MCP][cc]: `--transport http`, `--header`, OAuth with DCR, CIMD and
  `--client-id`.
- Claude help center, [Getting started with custom connectors using remote MCP][cai]: claude.ai connects from Anthropic's
  cloud over the public internet on port 443, redirect `https://claude.ai/api/mcp/auth_callback`, CIMD, DCR or a
  user-supplied client, refresh tokens with `offline_access`.
- Claude, [Authentication for connectors][cauth] (checked 2026-12-14): Claude uses CIMD when the authorization server metadata
  lists `client_id_metadata_document_supported: true` and `none` in `token_endpoint_auth_methods_supported`, else DCR; S256
  on every request and `code_challenge_methods_supported: ["S256"]`; `offline_access` appended when listed; refresh tokens
  rotated for public clients; the consent screen shows the redirect URI's hostname; 10 seconds for discovery and token
  endpoints, 30 for refresh.
- MCP specification 2026-07-28, [Client Registration][creg]: CIMD SHOULD, `client_id` an https URL with a path, the document's
  `client_id` equal to the URL, redirect URIs validated against it, cached by HTTP headers; DCR deprecated.
- MCP specification 2026-07-28, [Security Considerations][csec]: exact redirect URI match, PKCE with S256, SSRF on fetching a
  document, the redirect URI's host shown on the consent page and a warning for loopback-only clients.
