Feature: Every version records where it came from
  As a developer who syncs skills, agents, memory, settings and sessions from several machines
  I want each version to say which machine, system and build it was pushed from, as they were then
  So that I can tell where a change came from long after the machine was renamed, upgraded or retired

  ADR 0012 (registry#164). A push may send a Protostar-Provenance header: the operating system and its version, the
  architecture, the CLI and harness versions, and the folder it pushed from. The registry keeps it on every version it
  stores, with the machine's name and operating system as its row says at push time, and never changes it afterwards. A
  client that sends nothing still pushes; its versions still record their machine. A version stored before has only its
  machine id: the rest is unknown, never filled from what the machine says today.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario: A skill version keeps the machine, system and build it was pushed from, with the home folder as ~
    Given alice's client reports "os=windows; os-version=11%2026100; arch=x64; cli=0.31.0; harness=claude-code; harness-version=2.1.346; source=C%3A%5CUsers%5Calice%5C.claude%5Cskills%5Cdeploy"
    When alice pushes the skill "deploy" from her laptop
    Then version 1 of the skill "deploy" came from
      | machineName  | operatingSystem | operatingSystemVersion | architecture | cliVersion | harness     | harnessVersion | source                  |
      | alice-laptop | windows         | 11 26100               | x64          | 0.31.0     | claude-code | 2.1.346        | ~\.claude\skills\deploy |
    And the skill list says the current version of "deploy" came from "alice-laptop" running "windows"

  Scenario: A version keeps the machine's name and system from when it was pushed
    Given alice has pushed the skill "deploy" from her laptop
    When alice's laptop registers again as "alice-workstation" running "macos"
    And alice pushes the skill "deploy" from her laptop
    Then version 1 of the skill "deploy" came from "alice-laptop" running "linux"
    And version 2 of the skill "deploy" came from "alice-workstation" running "macos"

  Scenario: A client that reports nothing still pushes, and its version records the machine
    When alice pushes the skill "deploy" from her laptop
    Then version 1 of the skill "deploy" came from "alice-laptop" running "linux"
    And version 1 of the skill "deploy" has no CLI version, harness or source

  Scenario: A malformed header never refuses a push
    Given alice's client reports "%%%; os=; ==; arch"
    When alice pushes the agent "reviewer" from her laptop
    Then version 1 of the agent "reviewer" came from "alice-laptop" running "linux"

  Scenario: Memory, snapshot and session versions record where they came from
    Given alice's client reports "os=linux; os-version=ubuntu%2024.04; arch=arm64; cli=0.31.0; harness=claude-code"
    When alice pushes a memory file, her settings snapshot and a session from her laptop
    Then the memory file's version 1 came from "alice-laptop" running "linux" "ubuntu 24.04" with CLI "0.31.0"
    And her settings snapshot's current version came from "alice-laptop" running "linux" "ubuntu 24.04" with CLI "0.31.0"
    And reading her settings snapshot's version 1 says it came from "alice-laptop" running "linux" "ubuntu 24.04" with CLI "0.31.0"
    And the session came from "alice-laptop" running "linux" "ubuntu 24.04" with CLI "0.31.0"
    And the session's provenance has no source, since its path is its own
    And searching for "index" finds the memory file from "alice-laptop" running "linux" "ubuntu 24.04" with CLI "0.31.0"
    And searching for "where did this come from" finds the session from "alice-laptop" running "linux" "ubuntu 24.04" with CLI "0.31.0"
