Feature: The registry answers what clients used to work out from its data
  As a developer with the CLI and an agent both reaching my registry
  I want the registry to answer memory's base relation, what a project argument names, its limits, what a cluster covers and
  what a new memory note starts from
  So that every client decides these the same way, and none keeps a copy of the rules

  registry#133, ADR 0007. Each answer is new and gated by its own capability; the responses clients already use are unchanged.
  The rules themselves are the domain's (MemoryBaseRelation, ProjectReference, ClusterCoverage) and have unit tests; these
  scenarios hold what only the whole stack decides: owner scoping, the stored versions and their bases, HTTP and MCP agreeing.

  Background:
    Given a running registry
    And the user "alice" is signed in
    And alice has created the access token "agent"

  Rule: the registry says how a copy's base relates to a memory file's current version

    Scenario: Each base is answered by following every version's base back, not by its number
      Given alice has backed up the memory file "notes.md" as "one" in the folder "web"
      And alice has edited "notes.md" in "web" to "two" from version 1
      And alice's machine has pushed "notes.md" in "web" as "three" from version 1
      When alice asks how "notes.md" in "web" stands from these bases
        | path     | baseVersion |
        | notes.md | 1           |
        | notes.md | 2           |
        | notes.md | 3           |
        | notes.md | 0           |
        | gone.md  | 1           |
      Then the relations are, in order
        | path     | relation      | currentVersion |
        | notes.md | buildsOn      | 3              |
        | notes.md | parallel      | 3              |
        | notes.md | unchanged     | 3              |
        | notes.md | parallel      | 3              |
        | gone.md  | notInRegistry |                |
      And every answer about "notes.md" carries the file's id

    Scenario: A base synced as another file is parallel, and a file deleted for every machine says so
      Given alice has backed up the memory file "notes.md" as "one" in the folder "web"
      When alice deletes the memory file "notes.md" in "web" for every machine
      And alice asks how "notes.md" in "web" stands from version 1 synced as another file
      Then the one relation is "parallel" at version 1, deleted everywhere

    Scenario: Another user's project is not found
      Given alice has backed up the memory file "notes.md" as "one" in the folder "web"
      And the user "bob" is signed in
      When bob asks how "notes.md" stands in alice's project "web"
      Then the relations request is refused with 404 "unknown-project"

  Rule: a typed project argument names one project by one rule, over HTTP and MCP alike

    Scenario: An id, a whole name or text in one project finds it; shared text offers every match; nothing offers them all
      Given alice has projects "web", "website" and "webapi", with memory in "web" and "website" and sessions in all three
      Then looking up "web" finds the project "web"
      And looking up "SITE" finds the project "website"
      And looking up the id of "webapi" finds the project "webapi"
      And looking up "we" is refused with 409 "ambiguous-project" and the candidates "web, website, webapi"
      And looking up "we" among projects with memory is refused with 409 "ambiguous-project" and the candidates "web, website"
      And looking up "nothing" is refused with 404 "unknown-project" and the candidates "web, webapi, website"
      And looking up "." is refused with 400

    Scenario: The MCP tools that take a project refuse shared text with the same candidates as HTTP
      Given alice has projects "web", "website" and "webapi", with memory in "web" and "website" and sessions in all three
      When alice's agent connects to the MCP endpoint with the token "agent"
      Then the tool "list_sessions" with project "we" refuses with "ambiguous-project" and the candidates "web, website, webapi"
      And the tool "search" with project "we" refuses with "ambiguous-project" and the candidates "web, website, webapi"
      And the tool "get_memory" with project "we" refuses with "ambiguous-project" and the candidates "web, website"
      And the tool "list_sessions" with project "web" lists only the sessions of "web"

    Scenario: An older client's session filter still lists every project the text is in
      Given alice has projects "web", "website" and "webapi", with memory in "web" and "website" and sessions in all three
      When alice lists her sessions over HTTP with the project filter "we"
      Then the list holds the sessions of "web, website, webapi"

  Rule: a skill or agent lookup's project is the project the project rule names, over HTTP and MCP alike

    registry#200: the scope used to be every project with the text in its name. Now the text names one project as
    POST /v1/projects/lookup decides, or the lookup is refused with that lookup's type and candidates.

    Scenario Outline: Looking up a <kind> by name in a project named exactly, by text, by shared text and by no project's text
      Given alice has projects "web", "website" and "webapi", with memory in "web" and "website" and sessions in all three
      And alice has pushed a skill and an agent named "deploy" in each of "web, website"
      Then looking up the <kind> "deploy" in the project "web" finds the one of "web"
      And looking up the <kind> "deploy" in the project "SITE" finds the one of "website"
      And looking up the <kind> "deploy" in the id of "website" finds the one of "website"
      And looking up the <kind> "deploy" in the project "we" is refused with 409 "ambiguous-project" and the candidates "web, website, webapi"
      And looking up the <kind> "deploy" in the project "nothing" is refused with 404 "unknown-project" and the candidates "web, webapi, website"
      And looking up the <kind> "deploy" in the project "webapi" is refused with 404 "unknown-<kind>"

      Examples:
        | kind  |
        | skill |
        | agent |

    Scenario Outline: The MCP tool <tool> resolves its project by the same rule and refuses with the same candidates
      Given alice has projects "web", "website" and "webapi", with memory in "web" and "website" and sessions in all three
      And alice has pushed a skill and an agent named "deploy" in each of "web, website"
      When alice's agent connects to the MCP endpoint with the token "agent"
      Then the tool "<tool>" for "deploy" in the project "web" reads the one of "web"
      And the tool "<tool>" for "deploy" in the project "SITE" reads the one of "website"
      And the tool "<tool>" for "deploy" in the project "we" refuses with "ambiguous-project" and the candidates "web, website, webapi"
      And the tool "<tool>" for "deploy" in the project "nothing" refuses with "unknown-project" and the candidates "web, webapi, website"
      And the tool "<preview>" for "deploy" in the project "we" refuses with "ambiguous-project" and the candidates "web, website, webapi"

      Examples:
        | tool      | preview              |
        | get_skill | preview_delete_skill |
        | get_agent | preview_delete_agent |

  Rule: the registry advertises the limits a client sizes its requests by

    Scenario: The meta carries the registry's own limits
      When a client asks the registry for its meta
      Then the meta's limits are
        | limit                        | value    |
        | memoryFileBytes              | 262144   |
        | memoryFilesPerRequest        | 100      |
        | memoryRequestBytes           | 36001109 |
        | memoryPathLength             | 500      |
        | transcriptKeyPrefixMinLength | 4        |
        | transcriptChunkBytes         | 16777216 |
        | skillRequestBytes            | 22020096 |
        | configurationRequestBytes    | 15029589 |

  Rule: the registry serves what a new memory note starts from

    Scenario: The memory template is the same over HTTP and MCP, and a bad path is refused by both
      When alice asks for a new memory note's template at "notes/deploy.md"
      Then the memory template is "notes/deploy.md" with the text ""
      When alice's agent connects to the MCP endpoint with the token "agent"
      Then the tool get_memory_template answers the same for "notes/deploy.md"
      And a new memory note's template at "../escape.md" is refused over HTTP and MCP

  Rule: the registry answers what a cluster covers, by id, through its member projects

    Scenario: A cluster covers its own personal items and every skill and agent of its projects, over HTTP and MCP
      Given alice has pushed the personal skill "tidy" and the personal skill "other"
      And alice has pushed the skill "deploy" and the agent "tester" in the project "web"
      And alice has pushed the skill "deploy" in the project "api"
      And alice has a cluster "work" holding the skill "tidy" and the project "web"
      When alice asks what the cluster "work" covers
      Then the coverage lists the skills "tidy via member, deploy of web via project"
      And the coverage lists the agents "tester of web via project"
      And the coverage lists the projects "web" and no configuration
      And every covered item carries its id
      When alice's agent connects to the MCP endpoint with the token "agent"
      Then the tool "get_cluster_coverage" answers the same coverage for "work"
      And the coverage of the cluster "missing" is refused with 404 "unknown-cluster"
