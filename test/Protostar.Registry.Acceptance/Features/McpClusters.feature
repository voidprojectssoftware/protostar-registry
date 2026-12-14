Feature: An agent manages my clusters and sees my projects and machines through MCP
  As a developer
  I want an agent to manage my clusters and see my projects and machines through MCP
  So that "put these skills in the containers cluster" works from any agent

  The cluster tools call the service the cluster API calls, so what an agent changes is what the HTTP API then serves, and
  every refusal is the API's (ADR 0005, ADR 0007, registry#130). The registry cannot see a machine, so a folder is linked
  by naming it as list_projects shows it: a folder on a machine that a session was backed up from. Deleting a cluster is
  delete_cluster, which comes with the other destructive tools (registry#134).

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in
    And alice has the skill "notes", the agent "reviewer" and the project "demo"
    And alice has created the cluster "laptop"
    And alice has created the access token "agent"

  Rule: an agent manages a cluster

    Scenario: An agent creates a cluster, adds a skill and a project, and the HTTP API serves the same cluster
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent calls create_cluster "containers"
      And the agent adds "skill:notes, project:demo" to "containers"
      Then the agent changed "skill:notes, project:demo"
      And get_cluster "containers" lists "skill:notes, project:demo" with the ids the HTTP API gives them
      And the cluster "containers" holds "skill:notes, project:demo"
      And list_clusters lists "containers" as the HTTP API does

    Scenario: Adding a member twice and removing one that is not there are reported unchanged
      Given alice adds "notes" to "laptop"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent adds "skill:notes" to "laptop"
      Then the agent changed nothing, and "skill:notes" is reported unchanged
      When the agent removes "never-was" from "laptop"
      Then the agent changed nothing, and "never-was" is reported unchanged
      When the agent removes "skill:notes" from "laptop"
      Then the agent changed "skill:notes"
      And the cluster "laptop" holds ""

    Scenario: A name that fits a skill and an agent is refused with the candidates, as the HTTP API refuses it
      Given alice also has an agent "notes"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent adds "reviewer, notes" to "laptop"
      Then the agent is refused with problem "cluster-item-ambiguous" offering "skill:notes, agent:notes"
      And the cluster "laptop" holds ""
      When alice adds "reviewer, notes" to "laptop"
      Then the request is refused with 409 as "cluster-item-ambiguous", offering "skill:notes, agent:notes"
      And the agent's refusal names the same item and candidates, with the same ids

    Scenario: A project's own skill is refused with its project to add instead, and an unknown kind is refused
      Given alice's project has the skill "deploy"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent adds "skill:deploy" to "laptop"
      Then the agent is refused with problem "cluster-item-in-project" offering "project:demo"
      When the agent adds "plugin:deploy" to "laptop"
      Then the agent is refused with problem "invalid-argument"
      And the cluster "laptop" holds ""

    Scenario: An agent puts a configuration in a cluster, sees it, and a second one is refused naming the first
      Given alice has the configurations "global" and "work"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent adds "configuration:global, notes" to "laptop"
      Then the agent changed "configuration:global, skill:notes"
      And get_cluster "laptop" lists "skill:notes, configuration:global" with the ids the HTTP API gives them
      And list_clusters lists "laptop" as the HTTP API does
      When the agent adds "configuration:work" to "laptop"
      Then the agent is refused with problem "cluster-configuration-taken" offering ""
      And the agent's refusal names the configuration "global" the cluster carries
      When the agent removes "configuration:global" from "laptop"
      And the agent adds "work" to "laptop"
      Then the cluster "laptop" holds "skill:notes, configuration:work"

    Scenario: An agent renames a cluster, which keeps its members, and a taken name is refused
      Given alice adds "notes, reviewer" to "laptop"
      And alice has created the cluster "desktop"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent renames the cluster "laptop" to "desktop"
      Then the agent is refused with problem "cluster-name-taken"
      When the agent renames the cluster "laptop" to "travel"
      Then the cluster "travel" holds "skill:notes, agent:reviewer"
      And alice has no cluster "laptop"
      And get_cluster "laptop" is refused with problem "unknown-cluster"
      When the agent calls create_cluster "all"
      Then the agent is refused with problem "invalid-argument"

  Rule: an agent sees my projects and machines, and links a folder it can name

    Scenario: An agent links a folder outside git to a repo's project and unlinks it, and the HTTP API agrees
      Given alice has backed up a session in the repo folder "/home/alice/src/tools" and one in the plain folder "/home/alice/scratch"
      When alice's agent connects to the MCP endpoint with the token "agent"
      Then list_machines lists "alice-laptop"
      And list_projects lists the folder "/home/alice/scratch" on "alice-laptop" in the project "scratch", not linked
      When the agent links the folder "/home/alice/scratch" on "alice-laptop" to "tools"
      Then the agent's link outcome is "linked" to "tools"
      And over HTTP the folder "/home/alice/scratch" resolves to "tools" by "link"
      And over HTTP the session in "/home/alice/scratch" is filed under "tools"
      And list_projects lists the folder "/home/alice/scratch" on "alice-laptop" in the project "tools", linked
      When the agent unlinks the folder "/home/alice/scratch" on "alice-laptop"
      Then the agent's link outcome is "unlinked" to "scratch"
      And over HTTP the folder "/home/alice/scratch" resolves to "scratch" by "folder"

    Scenario: A folder no session came from, or a project that is not there, is refused and nothing changes
      Given alice has backed up a session in the repo folder "/home/alice/src/tools" and one in the plain folder "/home/alice/scratch"
      When alice's agent connects to the MCP endpoint with the token "agent"
      And the agent links the folder "/home/alice/elsewhere" on "alice-laptop" to "github.com/example/tools"
      Then the agent is refused with problem "unknown-folder" offering the folders "/home/alice/scratch, /home/alice/src/tools"
      When the agent links the folder "/home/alice/scratch" on "alice-laptop" to "no-such-project"
      Then the agent is refused with problem "unknown-project"
      And over HTTP the folder "/home/alice/scratch" resolves to "scratch" by "folder"

  Rule: a read-only token and another user change nothing

    Scenario: A read-only token is refused every cluster and project write, and nothing changes
      Given alice adds "notes" to "laptop"
      And alice has backed up a session in the repo folder "/home/alice/src/tools" and one in the plain folder "/home/alice/scratch"
      And alice has created the read-only access token "viewer"
      And alice's clusters and projects over HTTP are noted
      When alice's agent connects to the MCP endpoint with the token "viewer"
      Then every cluster and project write tool called with real arguments is refused as read-only
      And list_clusters, list_projects and list_machines still answer
      And alice's clusters and projects over HTTP are as they were

    Scenario: A read-only token sees a cluster's configuration and cannot change it
      Given alice has the configurations "global" and "work"
      And alice adds "global" to "laptop"
      And alice has created the read-only access token "viewer"
      When alice's agent connects to the MCP endpoint with the token "viewer"
      Then get_cluster "laptop" lists "configuration:global" with the ids the HTTP API gives them
      When the agent removes "configuration:global" from "laptop"
      Then the agent is refused with problem "read-only-access-token"
      When the agent adds "configuration:work" to "laptop"
      Then the agent is refused with problem "read-only-access-token"
      And the cluster "laptop" holds "configuration:global"

    Scenario: Another user's clusters, projects and machines are not reachable
      Given alice adds "notes" to "laptop"
      And alice has backed up a session in the repo folder "/home/alice/src/tools" and one in the plain folder "/home/alice/scratch"
      And alice's clusters and projects over HTTP are noted
      And bob has created the access token "bobs-agent"
      When bob's agent connects to the MCP endpoint with the token "bobs-agent"
      Then list_clusters and list_projects list nothing, and list_machines lists none of alice's machines
      And get_cluster "laptop" is refused with problem "unknown-cluster"
      When the agent adds "notes" to "laptop"
      Then the agent is refused with problem "unknown-cluster"
      When the agent removes "notes" from "laptop"
      Then the agent is refused with problem "unknown-cluster"
      When the agent renames the cluster "laptop" to "mine"
      Then the agent is refused with problem "unknown-cluster"
      When the agent links alice's folder "/home/alice/scratch" by her machine's id to alice's project
      Then the agent is refused with problem "unknown-folder"
      When the agent unlinks alice's folder "/home/alice/scratch" by her machine's id
      Then the agent is refused with problem "unknown-folder"
      And alice's clusters and projects over HTTP are as they were
