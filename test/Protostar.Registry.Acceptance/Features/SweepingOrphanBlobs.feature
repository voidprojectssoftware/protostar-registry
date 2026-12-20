@object-store
Feature: Content no session references is swept from the object store
  As an operator
  I want blobs left behind by a lost upload race removed in time
  So that the object store does not keep content the registry will never read

  A chunk's blob is written before its database row, so an append that loses a race, or fails after the put, leaves a
  blob no row names. Every instance sweeps those once they are older than ObjectStore:OrphanSweepGrace (24 hours by
  default), and never touches a blob a session uses. The sweep lists the store in pages and judges age by the store's
  own LastModified, so it runs here against each object store provider (ADR 0013, registry#207).

  Scenario: An old unreferenced chunk blob is swept, and a session's chunks stay
    Given a running registry whose orphan sweep grace period is zero
    And the user "alice" is signed in
    And alice backs up a session before the sweep, in which she typed "still here after the sweep"
    And the store holds a chunk blob that no session references
    When the orphan sweep runs
    Then the unreferenced blob is gone
    And alice reads back her session, with "still here after the sweep" in it

  Scenario: An unreferenced chunk blob younger than the grace period is kept
    Given a running registry
    And the store holds a chunk blob that no session references
    When the orphan sweep runs
    Then the unreferenced blob is still there

  Rule: the sweep-orphan-blobs command checks the schema before it deletes anything (registry#271)

    A build that does not know the database's schema cannot tell which blobs are referenced. The command does what
    Database:Migrate says first, as compact-sessions does: apply (the default) migrates, validate refuses a database
    that is behind, both refuse one a newer registry migrated, and off does not look.

    Background:
      Given a running registry whose orphan sweep grace period is zero
      And the store holds a chunk blob that no session references

    Scenario: On a current database the command sweeps
      When the operator runs sweep-orphan-blobs
      Then the command succeeds, having deleted 1 orphan
      And the unreferenced blob is gone

    Scenario Outline: On a database a newer registry migrated the command deletes nothing
      Given the database records a migration this build does not know, "29991231000000_FromTheFuture"
      When the operator runs sweep-orphan-blobs with Database:Migrate set to "<mode>"
      Then the command refuses, naming "29991231000000_FromTheFuture"
      And the unreferenced blob is still there

      Examples:
        | mode     |
        | apply    |
        | validate |

    Scenario: With validate, on a database that is behind, the command deletes nothing
      Given the database lacks this build's latest migration
      When the operator runs sweep-orphan-blobs with Database:Migrate set to "validate"
      Then the command refuses, naming this build's latest migration
      And the unreferenced blob is still there

    Scenario: By default, on a database that is behind, the command migrates and then sweeps
      Given the database lacks this build's latest migration
      When the operator runs sweep-orphan-blobs
      Then the command succeeds, having deleted 1 orphan
      And the database has every migration this build ships
      And the unreferenced blob is gone

    Scenario: With off the command sweeps without looking at the schema
      Given the database records a migration this build does not know, "29991231000000_FromTheFuture"
      When the operator runs sweep-orphan-blobs with Database:Migrate set to "off"
      Then the command succeeds, having deleted 1 orphan
      And the unreferenced blob is gone
