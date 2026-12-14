Feature: The filesystem object store starts only on the folder it wrote to
  As an operator running the registry with its session content in a folder
  I want it to refuse to start when that folder is not the one it wrote to
  So that a volume that failed to mount does not silently swallow new sessions and break the old ones

  With ObjectStore:Provider=filesystem, an unmounted volume leaves ObjectStore:Root an empty folder on the container's own
  disk. The folder carries a hidden marker holding a random id and the database records the same id; the registry starts
  only when they agree, or when the folder and the database are both new (registry#211, ADR 0013).

  Scenario: A new install takes its folder, and starts on it again
    Given a registry on the filesystem object store, in a new folder over an empty database
    Then the folder holds a store marker with the id the database recorded
    When alice backs up a session in which she typed "kept in the folder"
    And the registry restarts on the same folder
    Then alice reads back the session, with "kept in the folder" in it

  Scenario: An empty folder beside a database that holds sessions is refused, and nothing is written to it
    Given a registry on the filesystem object store, in a new folder over an empty database
    And alice backs up a session in which she typed "where did it go"
    When the registry restarts on an empty folder, as an unmounted volume leaves it
    Then the registry refuses to start, saying the folder looks unmounted
    And the empty folder is still empty

  Scenario: Another registry's folder is refused
    Given a registry on the filesystem object store, in a new folder over an empty database
    And alice backs up a session in which she typed "mine"
    And another registry on the filesystem object store, with a session in its own folder
    When the registry restarts on the other registry's folder
    Then the registry refuses to start, saying the folder belongs to another registry database

  Scenario: The operator adopts a folder on purpose, after copying the blobs in
    Given a registry on the filesystem object store, in a new folder over an empty database
    And alice backs up a session in which she typed "copied over"
    And the folder's blobs are copied into a new folder, without its marker
    When the registry restarts on the new folder
    Then the registry refuses to start, saying the folder looks unmounted
    When the operator adopts the new folder
    And the registry restarts on the new folder
    Then alice reads back the session, with "copied over" in it
