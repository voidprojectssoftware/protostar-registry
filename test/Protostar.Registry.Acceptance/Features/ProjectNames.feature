Feature: A project has a short name a person chooses
  As a developer who types a project into commands
  I want each project to have a short name, unique among mine, that I can change and the registry never does
  So that I can link, filter and add to clusters without typing a whole remote URL (registry#163, ADR 0010)

  What a project was called before, its remote or folder, is its origin: display only, and still the latest seen.

  Rule: projects that existed before names get one when the registry upgrades

    The migration names each project after the last segment of its origin (a stand-in after the end of its folder name, with
    -unplaced), in the order they were created, so the oldest keeps the plain name and the rest get -2, -3 and so on.

    Scenario: Projects whose origins end alike get distinct names, the oldest keeping the plain one
      Given a database migrated to just before project names, holding these projects, oldest first
        | owner | origin                                           | stand-in folder       | tie |
        | alice | github.com/acme/widget                           |                       |     |
        | alice | /home/alice/widget                               |                       |     |
        | alice | github.com/other/Widget                          |                       |     |
        | alice | widget-2                                         |                       |     |
        | alice | C:\\Users\\Alice\\Widget\\                       |                       |     |
        | alice | home-alice-src-zoe (folder not found)            | -home-alice-src-zoe   |     |
        | alice | home-alice-src-zoe (folder not found)            | -home-alice-src-zoe   |     |
        | alice | /tmp/3f2504e0-4f89-11d3-9a0c-0305e82c3301        |                       |     |
        | alice | /srv/!!!                                         |                       |     |
        | alice | github.com/acme/tied                             |                       | b   |
        | alice | github.com/other/tied                            |                       | a   |
        | bob   | github.com/acme/widget                           |                       |     |
      When the registry starts against it
      Then the projects are named, in the same order
        | name                                              |
        | widget                                            |
        | widget-2                                          |
        | widget-3                                          |
        | widget-2-2                                        |
        | widget-4                                          |
        | zoe-unplaced                                      |
        | zoe-unplaced-2                                    |
        | project-3f2504e0-4f89-11d3-9a0c-0305e82c3301      |
        | project                                           |
        | tied-2                                            |
        | tied                                              |
        | widget                                            |
      And each project's origin is what its name was
      And the names are the ones the registry gives a new project, by the same rule
      And undoing the migration and applying it again gives the same names

  Rule: the registry names a new project, and only a person renames it

    Background:
      Given a running registry
      And the user "alice" is signed in

    Scenario: A second repo whose remote ends the same is numbered, and a push never changes either name
      Given alice backs up memory from a repo "/home/alice/src/demo" with the remote "https://github.com/example/demo.git"
      And alice backs up memory from another repo "/home/alice/src/demo-again" with the remote "https://github.com/example/demo.git"
      Then alice's projects are "demo" from "github.com/example/demo" and "demo-2" from "github.com/example/demo"
      When alice renames "demo-2" to "Demo-Fork"
      Then the rename answers "renamed" with the name "demo-fork"
      When alice backs up memory from the second repo again, now with the remote "https://github.com/example/demo-fork.git"
      Then alice's projects are "demo" from "github.com/example/demo" and "demo-fork" from "github.com/example/demo-fork"

    Scenario: A name another project has is refused, naming that project, and nothing changes
      Given alice backs up memory from a repo "/home/alice/src/demo" with the remote "https://github.com/example/demo.git"
      And alice backs up memory from another repo "/home/alice/src/tools" with the remote "https://github.com/example/tools.git"
      When alice renames "tools" to "DEMO"
      Then the rename is refused with 409 as "project-name-taken", naming the project "demo"
      And alice's projects are "demo" from "github.com/example/demo" and "tools" from "github.com/example/tools"

    Scenario: Renaming frees the old name at once, with nothing left behind it
      Given alice backs up memory from a repo "/home/alice/src/demo" with the remote "https://github.com/example/demo.git"
      And alice backs up memory from another repo "/home/alice/src/tools" with the remote "https://github.com/example/tools.git"
      When alice renames "demo" to "old-demo"
      Then looking up "demo" answers 404
      When alice renames "tools" to "demo"
      Then the rename answers "renamed" with the name "demo"
      And alice's projects are "demo" from "github.com/example/tools" and "old-demo" from "github.com/example/demo"

    Scenario Outline: A name that breaks the rule is refused
      Given alice backs up memory from a repo "/home/alice/src/demo" with the remote "https://github.com/example/demo.git"
      When alice renames "demo" to "<name>"
      Then the rename is refused with 400

      Examples:
        | name                                 |
        | -demo                                |
        | has space                            |
        | a/b                                  |
        | 3f2504e0-4f89-11d3-9a0c-0305e82c3301 |

    Scenario: A project is found by its id, its name in any case, or its whole origin
      Given alice backs up memory from a repo "/home/alice/src/demo" with the remote "https://github.com/example/demo.git"
      Then looking up "DEMO", "github.com/example/demo" and the project's id each finds the project "demo"

    Scenario: A folder is linked to a project by its short name
      Given alice backs up memory from a repo "/home/alice/src/demo" with the remote "https://github.com/example/demo.git"
      When alice links the folder "/home/alice/scratch" to "demo"
      Then the folder "/home/alice/scratch" belongs to the project "demo"

    Scenario: A filter that is a project's whole name picks that project alone
      Given alice backs up memory from a repo "/home/alice/src/web" with the remote "https://github.com/example/web.git"
      And alice backs up memory from another repo "/home/alice/src/website" with the remote "https://github.com/example/website.git"
      Then searching memory in project "web" finds only the project "web"
      And searching memory in project "example/web" finds both projects
