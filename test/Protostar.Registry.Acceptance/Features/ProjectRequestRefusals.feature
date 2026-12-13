Feature: A project request that leaves out a required part is refused by name
  As a developer writing a client for the registry
  I want a resolve, link or unlink without its facts or machine id refused with 400 and a title naming the part
  So that I can see what to send, instead of a 500 that says nothing (registry#103)

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario Outline: A body without its facts is refused
    When alice posts <body> to "<path>"
    Then the request is refused with 400 and a title that starts "<title>"

    Examples:
      | path                 | body                              | title                    |
      | /v1/projects/resolve | an empty object                   | facts is required        |
      | /v1/projects/link    | an empty object                   | facts is required        |
      | /v1/projects/unlink  | an empty object                   | facts is required        |
      | /v1/projects/resolve | facts without a machine id        | machineId is required    |
      | /v1/projects/link    | facts without a machine id        | machineId is required    |
      | /v1/projects/unlink  | facts without a machine id        | machineId is required    |
      | /v1/projects/resolve | facts with null roots and remotes | facts.roots must be      |
      | /v1/projects/link    | facts with a null remote          | facts.remotes must be    |
      | /v1/projects/unlink  | facts without a working directory | facts.workingDirectory is required |
      | /v1/projects/link    | facts without a project to link   | Name the project to link |
