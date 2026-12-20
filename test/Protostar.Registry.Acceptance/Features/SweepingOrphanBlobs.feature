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
    And the user "alice" is signed in
    And alice backs up a session before the sweep, in which she typed "a session of this registry"
    And the store holds a chunk blob that no session references
    When the orphan sweep runs
    Then the unreferenced blob is still there

  Rule: the sweep-orphan-blobs command checks the schema, and never migrates (registry#271)

    A build that does not know the database's schema cannot tell which blobs are referenced. Whether Database:Migrate is
    apply (the default) or validate, the command refuses a database that is empty, behind, or migrated by a newer
    registry. It does not migrate one itself: a command that deletes must not create the schema it judges against. off
    does not look at the schema, as everywhere.

    Background:
      Given a running registry whose orphan sweep grace period is zero
      And the user "alice" is signed in
      And alice backs up a session before the sweep, in which she typed "still here after the command"
      And the store holds a chunk blob that no session references

    Scenario: On a current database the command sweeps, and a session's chunks stay
      When the operator runs sweep-orphan-blobs
      Then the command succeeds, having deleted 1 orphan
      And the unreferenced blob is gone
      And alice reads back her session, with "still here after the command" in it

    Scenario Outline: On a database a newer registry migrated the command deletes nothing
      Given the database records a migration this build does not know, "29991231000000_FromTheFuture"
      When the operator runs sweep-orphan-blobs with Database:Migrate set to "<mode>"
      Then the command refuses, naming "29991231000000_FromTheFuture"
      And the unreferenced blob is still there

      Examples:
        | mode     |
        | apply    |
        | validate |

    Scenario Outline: On a database that is behind the command deletes nothing and does not migrate
      Given the database lacks this build's latest migration
      When the operator runs sweep-orphan-blobs with Database:Migrate set to "<mode>"
      Then the command refuses, naming this build's latest migration
      And the unreferenced blob is still there

      Examples:
        | mode     |
        | apply    |
        | validate |

    Scenario Outline: Pointed at an empty database the command creates no tables and deletes nothing
      When the operator runs sweep-orphan-blobs against an empty database, with Database:Migrate set to "<mode>"
      Then the command refuses, naming this build's latest migration
      And the empty database still has no tables
      And the unreferenced blob is still there

      Examples:
        | mode     |
        | apply    |
        | validate |

    Scenario: With off the command sweeps without looking at the schema
      Given the database records a migration this build does not know, "29991231000000_FromTheFuture"
      When the operator runs sweep-orphan-blobs with Database:Migrate set to "off"
      Then the command succeeds, having deleted 1 orphan
      And the unreferenced blob is gone

  Rule: a database that references no chunk blob at all never empties a store (registry#271)

    To such a database every blob is an orphan. Most likely the registry was pointed at the wrong database or the wrong
    store, so a pass deletes nothing and warns. A registry whose last session was deleted keeps its orphans until it
    stores a session again.

    Background:
      Given a running registry whose orphan sweep grace period is zero
      And the store holds a chunk blob that no session references

    Scenario: The command deletes nothing and fails
      When the operator runs sweep-orphan-blobs
      Then the command fails, warning that the database and the store do not belong together
      And the unreferenced blob is still there

    Scenario: The background pass deletes nothing and warns once
      When the registry restarts with its background sweep on
      Then the registry soon warns once that the database and the store do not belong together
      And the unreferenced blob is still there

    Scenario: A session pushed while a pass runs does not let the rest of that pass delete
      Given the user "alice" is signed in
      When alice backs up a session after the sweep has judged its first page, before the page with the unreferenced blob
      Then the sweep stopped, having deleted nothing
      And the unreferenced blob is still there

  Rule: a registry stops sweeping once a newer one migrates its database (registry#273)

    The schema is checked when a registry starts, but a deploy can migrate the database while the old instance still
    serves. A newer release may reference blobs where the old one does not look, so each page of a pass checks again
    before it deletes. Database:Migrate=off does not look at the schema, as everywhere.

    Scenario: A serving registry whose database a newer one migrates deletes nothing on its next pass
      Given a registry serving with its background sweep running every second
      And the user "alice" is signed in
      And alice backs up a session before the sweep, in which she typed "still here after the deploy"
      When the database records a migration this build does not know, "29991231000000_FromTheFuture"
      And the store gains a chunk blob that no session references
      Then the next background pass warns once that a newer registry migrated the database
      And the unreferenced blob is still there

    Scenario: A pass already running stops at the next page
      Given a running registry whose orphan sweep grace period is zero
      And the user "alice" is signed in
      And alice backs up a session before the sweep, in which she typed "still here after the deploy"
      And the store holds a chunk blob that no session references
      When a sweep deletes an orphan on its first page, and the database records a migration this build does not know before the page with the unreferenced blob
      Then the sweep stopped, having deleted only the first page's orphan
      And the unreferenced blob is still there

    Scenario: With off the background sweep keeps sweeping
      Given a running registry
      And the user "alice" is signed in
      And alice backs up a session before the sweep, in which she typed "still here after the deploy"
      And the store holds a chunk blob that no session references
      And the database records a migration this build does not know, "29991231000000_FromTheFuture"
      When the registry restarts with Database:Migrate set to "off" and its background sweep running every second
      Then the background sweep soon deletes the unreferenced blob
