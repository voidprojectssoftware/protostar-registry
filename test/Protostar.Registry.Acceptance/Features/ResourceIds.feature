Feature: Every resource the API returns carries its id
  As a developer whose tools and agents record what they work on
  I want every resource the registry answers with to carry its own id
  So that anything can be named later without the name, project or machine it had then

  ADR 0009. This is the guard that keeps a new resource from shipping without `id`: it reads the OpenAPI document the
  registry generates and checks every object schema a successful answer returns, nested ones included. An object that is
  not a resource of its own (an envelope around a list, a part of a resource, a record of a use or a removal, an answer
  about the registry itself) is listed below with why; the list is exact, so a schema that gains an id leaves it.

  Scenario: Every object a successful answer returns has an id, or is listed here as not a resource
    Given a running registry
    Then every object schema a successful answer returns has an "id" property, except these
      | schema                         | why                                                                                              |
      | AccountListResponse            | envelope: the accounts, each with its id                                                         |
      | AgentListResponse              | envelope: the agents and the removed names                                                       |
      | AgentRemovedItem               | a removed name, not an agent: a tombstone never takes over an id; the agent it named keeps its own |
      | AgentRemovedVersionItem        | a version number and hash inside a removed name                                                  |
      | ApiMeta                        | about the registry itself                                                                        |
      | AgentTemplateResponse          | the text a new agent starts from, stored nowhere until a create makes the agent                  |
      | ApiLimits                      | about the registry itself: the bounds it enforces                                                |
      | ClusterChangeResponse          | envelope: the cluster (with its id) and the names changed                                        |
      | ClusterItemName                | a name inside a cluster change                                                                   |
      | ConfigurationDiffResponse      | a computed comparison, stored nowhere                                                            |
      | ConfigurationDiffSideResponse  | a side of a diff: names its machine, and its snapshot as snapshotId                              |
      | ConfigurationListResponse      | envelope: the named configurations (each with its id) and the removed names                      |
      | ConfigurationRemovedItem       | a removed name, not a configuration: a tombstone never takes over an id                          |
      | ConfigurationSourceResponse    | where a configuration version was copied from: a machine and its snapshot version                |
      | CreatedAccessTokenResponse     | envelope: the access token (with its id) and its value, shown once                               |
      | CreatedRecoveryLinkResponse    | a link shown once, naming its account as accountId; stored only as a hash                        |
      | CurrentAccessTokenResponse     | envelope: the access token (with its id) and the login                                           |
      | EntryDifferenceResponse        | one entry of a computed comparison                                                               |
      | InviteListResponse             | envelope: the invites, each with its id                                                          |
      | MachineSpecificResponse        | a reason inside a computed comparison                                                            |
      | MemoryCopyView                 | one machine's copy of a memory file, named by machineId inside the file                          |
      | MemoryMoveOrigin               | where a moved memory file was (project and path); the file's id is on the move answer         |
      | MemoryProjectContentResponse   | envelope: a project's memory files (each with its id), named by projectId                        |
      | MemoryProjectFilesResponse     | envelope: a project's memory files (each with its id), named by projectId                        |
      | MemoryProjectResponse          | a summary of a project's memory, named by projectId                                              |
      | MemoryPulledResponse           | envelope: the outcome of a pull, file by file                                                    |
      | MemoryTemplateResponse         | the text a new memory note starts from, stored nowhere until a create makes the file             |
      | MemoryPushResponse             | envelope: the outcome of a push, file by file                                                    |
      | MemoryRelations                | envelope: one answer per copy asked about, named by projectId                                    |
      | MemoryVersionBase              | a version number inside a memory file                                                            |
      | MemoryVersionView              | a version inside a memory file, named by its number                                              |
      | Provenance                     | where one version came from, part of that version; names its machine as machineId                |
      | ProjectFolderListing           | a folder a project was seen in on a machine, not a resource; the machine carries its id          |
      | ProjectLinkResponse            | envelope: the project (with its id) and the names that moved                                     |
      | ProjectRenameResponse          | envelope: the rename's outcome and the project, which carries its id                             |
      | ProjectSuggestion              | a suggestion naming a project by projectId                                                       |
      | ProjectViewResponse            | a folder's view: the project the folder resolves to, named by projectId                          |
      | SecretPatternResponse          | one secret pattern, named by its type, inside the served set                                     |
      | SecretPatternsResponse         | the secret patterns the registry holds values back with, named by their version; stored nowhere  |
      | SignedOutResponse              | counts of what a recovery link's sign-out-everywhere ended                                       |
      | SkillBulkPushResponse          | envelope: one answer per skill pushed, each with its id                                          |
      | SkillFileResponse              | a file inside a skill version, named by its path                                                 |
      | SkillListResponse              | envelope: the skills and the removed names                                                       |
      | SkillRemovedItem               | a removed name, not a skill: a tombstone never takes over an id; the skill it named keeps its own |
      | SkillRemovedVersionItem        | a version number and hash inside a removed name                                                  |
      | SkillTemplateFile              | a file of a new skill's template, named by its path                                              |
      | SkillTemplateResponse          | the files a new skill starts from, stored nowhere until a create makes the skill                 |
      | SnapshotListResponse           | envelope: the snapshots, each with its id                                                        |
      | SyncStateAnswer                | how one local copy stands, answering a question about it; not a resource                         |
      | SyncStateResponse              | envelope: one answer per copy asked about                                                        |
      | TokenResponse                  | an OAuth token answer, shaped by RFC 6749                                                        |
      | TranscriptAgentResponse        | a use of an agent in a transcript, naming the agent as agentId                                   |
      | TranscriptDetailResponse       | envelope: the transcript and its subagents, each with its id                                     |
      | TranscriptSkillResponse        | a use of a skill in a transcript, naming the skill as skillId                                    |
      | UserInfoResponse               | OpenID Connect userinfo, shaped by the standard (sub is the user's id)                           |
      | VersionEventItem               | a rename or delete on one version of a history; not a resource                                   |
      | VersionHistoryItem             | one version in a history, named by its number within its item; not a resource                   |
