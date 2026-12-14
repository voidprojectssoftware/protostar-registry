@object-store
Feature: Sessions are stored compressed with zstd and read back exactly as uploaded
  As a developer backing up my sessions
  I want the registry to store them in as little space as it can
  So that a self-hosted registry's object store holds my whole history, and reading a session still gives me the bytes I uploaded

  Every chunk the registry stores is zstd (registry#201, ADR 0014), whatever Content-Encoding the client sent it with,
  and records its encoding in its row. Chunks an earlier registry stored as gzip are not rewritten: they keep the
  encoding "gzip" and every reader decodes them by it. "An earlier registry stored it as gzip" is set up by replacing
  the chunk's blob with the gzip of its bytes and its row's encoding with gzip, which is what such a chunk looks like.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario Outline: A chunk uploaded <sent as> is stored as zstd and reads back byte for byte
    When alice backs up a session of repetitive tool output, sent <sent as>
    Then the session's chunk is stored as "zstd"
    And downloading the session gives exactly the bytes she uploaded
    And the session's storedBytes is less than a fifth of its length

    Examples:
      | sent as   |
      | raw       |
      | gzip      |
      | zstd      |

  Scenario: A chunk an earlier registry stored as gzip still reads, summarizes and indexes as before
    Given an earlier registry stored a session in which alice typed "the gzip era"
    And a later chunk in which she typed "the zstd era" is stored as zstd
    Then the session's chunks are stored as "gzip" and "zstd"
    And downloading the session gives exactly the bytes she uploaded
    And reading the session redacted gives both prompts
    When the session was processed by an older registry and a reprocessing pass runs
    Then the session shows the first prompt "the gzip era" and 2 prompts

  Scenario: An encoding the registry cannot read is refused and nothing is stored
    When alice uploads a chunk with Content-Encoding "br"
    Then the upload is refused with 400
    And the session holds no chunks

  Scenario: A zstd body that is not zstd is refused
    When alice uploads a chunk with Content-Encoding "zstd" whose body is not zstd
    Then the upload is refused with 400
    And the session holds no chunks

  Scenario: A small zstd body that expands past 16 MiB is refused
    When alice uploads a zstd chunk of 17 MiB of newlines
    Then the upload is refused with 413
    And the session holds no chunks
