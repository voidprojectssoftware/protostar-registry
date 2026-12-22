Feature: The registry makes its own token keys and never replaces them by itself
  As someone running my own registry
  I want it to make the keys it signs tokens with and to stop when they are gone
  So that I have nothing to prepare, and a volume that failed to mount does not sign everybody out

  With OpenIddict__KeysFolder set and no certificate configured, the first start makes both keys in that folder (ADR 0019). An
  empty folder beside a database without accounts is a new registry. Beside a database with accounts it is a loss.

  Scenario: Somebody who signed in stays signed in when the registry restarts
    Given a registry that keeps its token keys in a new folder
    And alice has signed in to it
    When it restarts on the same folder of token keys
    Then alice's token from before still works

  Scenario: A database that does not exist yet is a new registry's
    When a registry that keeps its token keys in a new folder starts on a database that does not exist
    Then it has made its token keys and the database

  Scenario: Two instances that start together use one set of keys
    Given a registry that keeps its token keys in a new folder
    And alice has signed in to it
    When a second instance starts on the same folder of token keys
    Then the second instance takes alice's token

  Scenario: An empty folder beside a database with accounts is refused, until the operator gives the keys up
    Given a registry that keeps its token keys in a new folder
    And alice has signed in to it
    When it restarts on an empty folder of token keys
    Then it refuses to start, saying to restore the token keys, and the folder is still empty
    When the operator runs make-token-keys on the empty folder
    And it restarts on the empty folder again
    Then alice's token from before no longer works
    And alice can sign in again
