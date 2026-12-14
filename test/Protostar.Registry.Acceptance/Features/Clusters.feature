Feature: A cluster groups skills, agents and projects
  As the owner of many skills and agents
  I want to group some of them under a name
  So that I can deliver just those

  A cluster holds references, not copies or names (ADR 0005, protostar-cli#159).

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in
    And alice has the skill "notes", the agent "reviewer" and the project "demo"
    And alice has created the cluster "laptop"

  Scenario: A cluster holds skills, agents and projects, and outlives none of them
    When alice adds "notes, reviewer, demo" to "laptop"
    Then the cluster "laptop" holds "skill:notes, agent:reviewer, project:demo"
    When alice removes "agent:reviewer" from "laptop"
    Then the cluster "laptop" holds "skill:notes, project:demo"
    When alice deletes the cluster "laptop"
    Then alice has no cluster "laptop"
    But alice still has the skill "notes", the agent "reviewer" and the project

  Scenario: A renamed member stays, a deleted one drops out, and a new one of its name does not join
    Given alice adds "notes, reviewer" to "laptop"
    When alice renames the skill "notes" to "field-notes"
    Then the cluster "laptop" holds "skill:field-notes, agent:reviewer"
    When alice deletes the skill "field-notes"
    And alice deletes the agent "reviewer"
    Then the cluster "laptop" holds ""
    When alice pushes a new skill "field-notes" and a new agent "reviewer"
    Then the cluster "laptop" holds ""

  # The one way a project is deleted: the stand-in for a shallow clone, once a full clone shows which repo it is.
  # Its memberships follow it to the repo's project (registry#107), and so does its name (ADR 0010): the full clone's
  # project was named "tools-2" only because the stand-in held "tools". A project is also named by its whole origin.
  Scenario: A shallow clone's stand-in, replaced by the repo's project, leaves that project in its clusters
    Given alice has a session in a shallow clone of "github.com/example/tools"
    And alice adds "project:github.com/example/tools" to "laptop"
    And the cluster "laptop" holds "project:tools"
    When alice backs up a session in a full clone of "github.com/example/tools"
    Then the cluster "laptop" holds "project:tools"
    And the project in "laptop" is the one the full clone belongs to

  Scenario: A cluster that held the stand-in and the repo's project holds the project once
    Given alice has a session in a shallow clone of "github.com/example/tools"
    And alice has a session in a full clone of "github.com/example/tools" that has no remote yet
    And alice adds "project:tools, project:full" to "laptop"
    And the cluster "laptop" holds "project:full, project:tools"
    When alice backs up a session in that full clone, now with its remote
    Then the cluster "laptop" holds one project
    And the project in "laptop" is the one the full clone belongs to

  # A cluster carries one configuration, which protostar sync applies (ADR 0004, protostar-cli#215; owner, 2026-12-13).
  Scenario: A cluster carries one configuration, and a second is refused naming the first
    Given alice has the configurations "global" and "work"
    When alice adds "configuration:global, notes" to "laptop"
    Then the cluster "laptop" holds "skill:notes, configuration:global"
    When alice adds "configuration:work" to "laptop"
    Then the request is refused with 409 as "cluster-configuration-taken", offering ""
    And the refusal names the configuration "global" the cluster carries
    And the cluster "laptop" holds "skill:notes, configuration:global"
    When alice adds "configuration:global, configuration:work" to "laptop"
    Then the request is refused with 409 as "cluster-configuration-taken", offering ""
    When alice removes "configuration:global" from "laptop"
    And alice adds "work" to "laptop"
    Then the cluster "laptop" holds "skill:notes, configuration:work"

  Scenario: A renamed configuration stays in its cluster, and a deleted one leaves
    Given alice has the configurations "global" and "work"
    And alice adds "global" to "laptop"
    When alice renames the configuration "global" to "base"
    Then the cluster "laptop" holds "configuration:base"
    When alice deletes the configuration "base"
    Then the cluster "laptop" holds ""
    When alice adds "work" to "laptop"
    Then the cluster "laptop" holds "configuration:work"

  Scenario: Two machines adding different configurations at once leave the cluster with one
    Given alice has the configurations "global" and "work"
    When two machines add the configurations "global" and "work" to "laptop" at the same time, 10 times over
    Then each time one request succeeded and the other was refused with 409

  Scenario: Renaming a cluster keeps its members
    Given alice adds "notes" to "laptop"
    And alice has created the cluster "desktop"
    Then alice renaming the cluster "laptop" to "desktop" is refused with 409
    When alice renames the cluster "laptop" to "travel"
    Then the cluster "travel" holds "skill:notes"
    And alice has no cluster "laptop"

  Scenario: Adding a member twice and removing one that is not there change nothing
    Given alice adds "notes" to "laptop"
    When alice adds "skill:notes" to "laptop"
    Then nothing changed, and "skill:notes" is reported
    When alice removes "never-was" from "laptop"
    Then nothing changed, and "never-was" is reported

  Scenario: A name that fits more than one item is refused with what it could mean
    Given alice also has an agent "notes"
    When alice adds "reviewer, notes" to "laptop"
    Then the request is refused with 409 as "cluster-item-ambiguous", offering "skill:notes, agent:notes"
    And the cluster "laptop" holds ""
    When alice adds "skill:notes, agent:notes" to "laptop"
    And alice removes "notes" from "laptop"
    Then the request is refused with 409 as "cluster-item-ambiguous", offering "skill:notes, agent:notes"
    And the cluster "laptop" holds "skill:notes, agent:notes"

  Scenario: Two projects from the same remote are told apart by name or id
    Given alice also has another project from "github.com/example/demo"
    When alice adds "project:github.com/example/demo" to "laptop"
    Then the request is refused with 409 as "cluster-item-ambiguous", offering "project:demo, project:demo-2"
    And the offered names are unique
    When alice adds the first offered project to "laptop" by its id
    And alice adds "project:demo-2" to "laptop"
    Then the cluster "laptop" holds "project:demo, project:demo-2"

  Scenario: A project's own skill is a member only through its project
    Given alice's project has the skill "deploy"
    When alice adds "deploy" to "laptop"
    Then the request is refused with 409 as "cluster-item-in-project", offering "project:demo"

  Scenario: An unknown item is refused, naming projects whose name or origin it is part of
    When alice adds "example/demo" to "laptop"
    Then the request is refused with 404 as "unknown-cluster-item", offering "project:demo"

  Scenario Outline: A cluster's name cannot be mistaken for an option
    Then alice creating the cluster "<name>" is refused with 400

    Examples:
      | name  |
      | --all |
      | all   |
      | a b   |

  Scenario: Another user cannot see or change a cluster
    Given alice adds "notes" to "laptop"
    Then bob has no clusters
    And bob gets 404 from every request that names the cluster "laptop"
    And the cluster "laptop" holds "skill:notes"
    When bob creates the cluster "laptop"
    And bob adds "notes" to "laptop"
    Then the request is refused with 404 as "unknown-cluster-item", offering ""

  Scenario: Machines that add and remove at the same time all succeed
    Given alice has 8 more skills
    When two machines add those skills to "laptop" at the same time, in opposite orders, 10 times over
    Then every request succeeded
    And the cluster "laptop" holds those skills

  Scenario: Machines that add different skills at the same time both succeed
    Given alice has 8 more skills
    When 8 machines each add one of those skills to "laptop" at the same time
    Then every request succeeded
    And the cluster "laptop" holds those skills
