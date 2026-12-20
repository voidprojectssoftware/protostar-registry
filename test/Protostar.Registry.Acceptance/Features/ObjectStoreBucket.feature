Feature: The registry runs only on the bucket that belongs to its database
  As an operator running the registry with its session content in a bucket
  I want it to refuse a bucket that is not its own
  So that a wrong setting does not let one registry's sweep delete another's sessions

  The bucket carries a marker object holding a random id and the database records the same id; the registry starts only when
  they agree (registry#274, ADR 0016). A bucket without a marker is taken when it and the database are both empty, or when it
  holds the session content the database references, which is how a registry from before markers upgrades by itself.
  Everything here runs behind a proxy that allows only the object calls and ListBucket a least-privilege role has.

  Rule: what starts

    Scenario: A new install takes its empty bucket, and every later start is one small read
      Given a registry on a new, empty bucket over an empty database
      Then the registry started
      And the bucket's marker holds the id its database recorded
      When alice stores a session in which she typed "kept in the bucket"
      And the registry restarts
      Then the registry started
      And that start made 1 S3 call, reading the marker
      And alice still reads "kept in the bucket"

    Scenario: A registry from before markers upgrades by itself
      Given a registry from before markers, whose bucket holds alice's 12 sessions
      When the registry restarts
      Then the registry started
      And that start made at most 13 S3 calls, 1 of them a write
      And the bucket's marker holds the id its database recorded
      And alice still reads "session 12"
      When the registry restarts
      Then that start made 1 S3 call, reading the marker

    Scenario: A registry from before markers that once used a folder upgrades by itself
      Given a registry from before markers, whose bucket holds alice's 2 sessions
      And its database still has the record of a folder it used before the bucket
      When the registry restarts
      Then the registry started
      And the bucket's marker holds the id its database recorded

    Scenario: Several instances starting at once on an unmarked bucket agree on one marker
      Given a registry from before markers, whose bucket holds alice's 3 sessions
      When 4 instances run at the same moment
      Then every instance ran
      And the bucket's marker holds the id its database recorded

    Scenario Outline: A first start that died part way is finished by the next
      Given a registry from before markers, whose bucket holds alice's 2 sessions
      And a first start died after <step>
      When the registry restarts
      Then the registry started
      And the bucket's marker holds the id its database recorded

      Examples:
        | step                                          |
        | recording the id, before writing the marker   |
        | writing the marker, before noting it was done |

    Scenario: A database restored from a backup taken after the bucket was marked starts
      Given a registry on a new, empty bucket over an empty database
      And alice stores a session in which she typed "before the backup"
      When the registry's database is backed up, alice stores another session, and the backup is restored
      Then the registry started
      And alice still reads "before the backup"

    Scenario: A registry started beside an object store that is still starting waits for it
      Given a registry on a new, empty bucket over an empty database
      When the registry restarts while the object store is still starting, which then comes up
      Then the registry started

  Rule: what is refused, with nothing changed

    Scenario: An empty database beside a bucket full of sessions
      Given a registry from before markers, whose bucket holds alice's 2 sessions
      When a registry with an empty database starts on that bucket
      Then it refuses, saying "it holds blobs while this database references no session content"
      And the bucket is as it was, without a marker

    Scenario: A database with sessions beside an empty bucket
      Given a registry from before markers, whose bucket holds alice's 2 sessions
      When the registry restarts on an empty bucket
      Then it refuses, saying "it holds only 0 of 2 blobs checked"
      And the bucket is as it was, without a marker

    Scenario: Another registry's bucket, when neither registry has a marker yet
      Given a registry from before markers, whose bucket holds alice's 2 sessions
      When another registry from before markers, with sessions of its own, starts on that bucket
      Then it refuses, saying "it holds only 0 of 2 blobs checked"
      And the bucket is as it was, without a marker

    Scenario: The second of two new registries given one bucket
      Given a registry on a new, empty bucket over an empty database
      When a registry with an empty database starts on that bucket
      Then it refuses, saying "belongs to another registry database"
      And the bucket's marker holds the id its database recorded

    Scenario: A database restored from a backup taken before the bucket was marked, until the operator adopts the bucket
      Given a registry on a new, empty bucket over an empty database
      And alice stores a session in which she typed "from long ago"
      And its database is put back to before the bucket was marked
      When the registry restarts
      Then it refuses, saying "belongs to another registry database"
      When the operator runs adopt-object-store
      Then the command says the bucket holds 1 of 1 blobs checked
      When the registry restarts
      Then the registry started
      And alice still reads "from long ago"

    Scenario: A bucket restored without its marker, until the operator adopts it
      Given a registry on a new, empty bucket over an empty database
      And alice stores a session in which she typed "restored"
      And the bucket loses its marker
      When the registry restarts
      Then it refuses, saying "this database has used a marked one before"
      When the operator runs adopt-object-store
      And the registry restarts
      Then the registry started
      And alice still reads "restored"

    Scenario: A bucket that does not exist, which the registry may not create
      When a registry that may not create its bucket starts on one that does not exist
      Then it refuses, saying "could not be read"

  Rule: a command or a running registry never deletes from a bucket that is not recognised, whatever Database:Migrate says

    Scenario Outline: The commands refuse another registry's bucket
      Given a registry on a new, empty bucket over an empty database
      And alice stores a session in which she typed "not yours to delete"
      When another registry with a session of its own runs <command> on that bucket with Database:Migrate set to "<mode>"
      Then the command exits 1, saying "belongs to another registry database"
      And the registry restarts
      And alice still reads "not yours to delete"

      Examples:
        | command            | mode     |
        | sweep-orphan-blobs | off      |
        | sweep-orphan-blobs | validate |
        | compact-sessions   | off      |

    Scenario: The sweep command does not take a bucket, it waits for the registry to
      Given a registry from before markers, whose bucket holds alice's 2 sessions
      When the operator runs sweep-orphan-blobs on it
      Then the command exits 1, saying "start the registry on it once"
      And the bucket is as it was, without a marker

    Scenario: A registry still serving when its bucket is adopted by another database stops sweeping and compacting
      Given a registry on a new, empty bucket over an empty database
      And alice stores a session in which she typed "one chunk", then another turn
      When another database adopts the bucket and stores a blob in it
      Then the first registry's sweep stops, having deleted nothing
      And the first registry's compaction stops, having moved nothing

    Scenario: A copied environment is told apart from the original once it adopts its copy
      Given a registry on a new, empty bucket over an empty database
      And alice stores a session in which she typed "in both"
      When the database and the bucket, marker included, are copied to a second environment
      And the second environment runs adopt-object-store on its copy
      Then the second environment starts on its copy
      And the second environment refuses the original bucket, saying "belongs to another registry database"
      When the registry restarts
      Then the registry started
      And alice still reads "in both"
