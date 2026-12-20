@object-store
Feature: A session's small chunks are stored together as soon as it ends, and read back exactly as uploaded
  As a developer whose sessions are backed up after every turn
  I want the registry to store a session's many small chunks as one compressed blob once it ends
  So that my history takes a fraction of the space, while every read, hash and position stays what it was

  A hook push sends each turn as a chunk of its own, and zstd only finds a transcript's repetition within one blob.
  Compaction (registry#201, ADR 0014) rewrites a transcript's runs of chunks as blobs of up to 16 MiB, and deletes the
  blobs it replaced. Each chunk keeps its id, offset, length and SHA-256; only where its bytes are stored changes.
  Events start it, never a timer: a push that says the session ended, an append that leaves 32 loose chunks (or 8 MiB),
  and the registry's start. It runs on a worker beside the requests, so "soon" waits for it, up to 30 seconds.
  Gzip chunks an earlier registry stored are left alone; the operator's compact-sessions command recompresses them.
  "Holds" is a test-only row lock on the session's chunks, so a step can stop a compaction just before it saves.

  Scenario: A session that ends is compacted straight away, and every read gives back what was uploaded
    Given a running registry that compacts sessions as events arrive
    And the user "alice" is signed in
    And alice has backed up a session as 30 hook pushes, each repeating the same tool output, the last saying the session ended
    Then the session's 30 chunks are soon stored in 1 blob
    And the store soon holds 1 chunk blob
    And every chunk keeps its id, offset, length and SHA-256
    And the session's storedBytes is less than a third of what its first 29 chunks took
    And downloading the session gives exactly the bytes she uploaded
    And reading the session redacted gives all 30 prompts
    And after a reprocessing pass rebuilds its summary it shows 30 prompts

  Scenario: A session that says it ended again is compacted again, and one with nothing to compact is left as it is
    Given a running registry that compacts sessions as events arrive
    And the user "alice" is signed in
    And alice has backed up a session as 3 hook pushes, each repeating the same tool output, the last saying the session ended
    Then the session's 3 chunks are soon stored in 1 blob
    When alice pushes another turn, saying the session ended
    Then the session's 4 chunks are soon stored in 1 blob
    And the store soon holds 1 chunk blob
    When the registry compacts the session
    Then it compacted nothing
    And downloading the session gives exactly the bytes she uploaded

  Scenario: A session whose last push had nothing new to send says it ended on its own, and is compacted straight away
    Given a running registry that compacts sessions as events arrive
    And the user "alice" is signed in
    And alice has backed up a session as 5 hook pushes, each repeating the same tool output
    When alice says the session ended, with no chunk to carry it
    Then the session's 5 chunks are soon stored in 1 blob
    And the store soon holds 1 chunk blob
    And every chunk keeps its id, offset, length and SHA-256
    And downloading the session gives exactly the bytes she uploaded
    When alice says the session ended, with no chunk to carry it
    Then the session's 5 chunks are stored in 1 blob

  Scenario: Only the owner can say a session ended, and only of a session the registry holds
    Given a running registry that compacts sessions as events arrive
    And the user "alice" is signed in
    And the user "bob" is signed in
    And alice has backed up a session as 3 hook pushes, each repeating the same tool output
    Then bob saying alice's session ended is refused as an unknown transcript
    And alice saying a session she never backed up ended is refused as an unknown transcript
    And the session's 3 chunks are stored in 3 blobs

  Scenario: A long session is compacted once it has 32 loose chunks, before it ends
    Given a running registry that compacts sessions as events arrive
    And the user "alice" is signed in
    And alice has backed up a session as 32 hook pushes, each repeating the same tool output
    Then the session's 32 chunks are soon stored in 1 blob
    And the store soon holds 1 chunk blob
    And downloading the session gives exactly the bytes she uploaded

  Scenario: A session with loose chunks when the registry starts is compacted
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up a session as 3 hook pushes, each repeating the same tool output
    When the registry restarts, compacting sessions as events arrive
    Then the session's 3 chunks are soon stored in 1 blob
    And downloading the session gives exactly the bytes she uploaded

  Scenario: Gzip chunks an earlier registry stored are left to the operator's command
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up a session as 3 hook pushes, each repeating the same tool output
    And an earlier registry stored each of its chunks as gzip
    When the registry compacts the session
    Then the session's 3 chunks are stored in 3 blobs, as "gzip"
    When the operator runs compact-sessions
    Then the session's 3 chunks are stored in 1 blob, as "zstd"
    And the store holds 1 chunk blob
    And downloading the session gives exactly the bytes she uploaded

  Scenario: A download that read the session's chunks before compaction moved them still gives back every byte
    Given a running registry whose object store can hold a chunk read
    And the user "alice" is signed in
    And alice has backed up a session as 3 hook pushes, each repeating the same tool output
    When alice starts downloading the session and the object store holds its first chunk read
    And the registry compacts the session
    And the object store lets the held read go on
    Then alice's download gives exactly the bytes she uploaded
    And the store holds 1 chunk blob

  Scenario: Two compactions of the same chunks never leave a chunk in a blob that is gone
    Given a running registry that compacts sessions as events arrive
    And the user "alice" is signed in
    And alice has backed up a session as 3 hook pushes, each repeating the same tool output
    And the test holds the session's chunks
    When a compaction of the session starts and waits for the held chunks
    And alice pushes another turn, saying the session ended
    And the registry's own compaction waits for the held chunks too
    And the test lets go of the session's chunks
    Then the session's 4 chunks are soon stored in 1 blob
    And the store soon holds 1 chunk blob
    And downloading the session gives exactly the bytes she uploaded

  Scenario: A compaction that stops before it saves leaves the session reading from its old blobs
    Given a running registry
    And the user "alice" is signed in
    And alice has backed up a session as 3 hook pushes, each repeating the same tool output
    And the test holds the session's chunks
    When a compaction of the session starts and waits for the held chunks
    And that compaction is stopped
    And the test lets go of the session's chunks
    Then the session's 3 chunks are stored in 3 blobs
    And downloading the session gives exactly the bytes she uploaded
    When the orphan sweep runs with no grace period
    Then it deleted 1 blob, and the store holds 3 chunk blobs
    And downloading the session gives exactly the bytes she uploaded

  Rule: a registry stops compacting once a newer one migrates its database (registry#273)

    Compaction rewrites where a chunk is stored and deletes the old blob at once. A newer release may keep that place
    somewhere this build does not write, so a migration this build does not know stops it, even one that commits while a
    compaction is under way.

    Background:
      Given a running registry
      And the user "alice" is signed in
      And alice has backed up a session as 3 hook pushes, each repeating the same tool output

    Scenario: A compaction that starts after the migration changes nothing
      When the database records a migration this build does not know, "29991231000000_FromTheFuture"
      And the registry compacts the session
      Then it stopped, having compacted nothing
      And the session's 3 chunks are stored in 3 blobs
      And the store holds 3 chunk blobs

    Scenario: A compaction under way when the migration commits saves and deletes nothing
      Given the test holds the session's chunks
      When a compaction of the session starts and waits for the held chunks
      And the database records a migration this build does not know, "29991231000000_FromTheFuture"
      And the test lets go of the session's chunks
      Then that compaction stopped, having compacted nothing
      And the session's 3 chunks are stored in 3 blobs
      And the store holds 3 chunk blobs
      And downloading the session gives exactly the bytes she uploaded
