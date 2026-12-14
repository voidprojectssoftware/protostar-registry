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
