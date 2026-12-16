Feature: A memory version is dated when it was written on the machine, not when the registry received it
  As a developer who backs up notes I wrote long ago
  I want each memory version dated by when I wrote it
  So that a search hit or `memories show` does not tell me an old note is from today (registry#227)

  A push may carry each file's writtenAt, its modification time on the machine. The version the push creates keeps it,
  and createdAt stays when the registry stored it. A version pushed without one, or with one the registry cannot
  believe (after its own clock by more than a few minutes, or before the Unix epoch), reads as createdAt.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario: A note written a month ago is dated a month ago everywhere it is read
    When alice backs up a memory note about the walrus written 30 days ago
    Then the note's version in her file list is dated 30 days ago, and was stored today
    And the note read as `memories show` reads it is dated 30 days ago
    And a search for "walrus" finds the note dated 30 days ago

  Scenario: A note pushed without a written time is dated when the registry stored it
    When alice backs up a memory note about the walrus with no written time
    Then the note's version in her file list is dated when it was stored
    And a search for "walrus" finds the note dated when it was stored

  Scenario Outline: A written time from a clock the registry cannot believe is dropped
    When alice backs up a memory note about the walrus written at <written>
    Then the note's version in her file list is dated when it was stored

    Examples:
      | written                   |
      | one day from now          |
      | 1960-01-01T00:00:00+00:00 |

  Scenario: A clock a little ahead is believed, as now
    When alice backs up a memory note about the walrus written at two minutes from now
    Then the note's version in her file list is dated when it was stored

  Scenario: Sending the same content again and pulling it never move the date
    Given alice has backed up a memory note about the walrus written 30 days ago
    When her desktop sends the same note written today
    And her desktop records a pull of the note
    Then the note's version in her file list is dated 30 days ago, and was stored today
    And a search for "walrus" finds the note dated 30 days ago
