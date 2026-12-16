@object-store
Feature: A machine's last-seen time moves when it sends something, not when it is renamed
  As a developer looking at my machines
  I want "last seen" to say when a machine last backed something up
  So that renaming an old laptop from my desktop does not make it look active just now

  A rename is a PUT to the machine's registration, which any of the user's machines may send (cli#317). It changes the
  name, not when the machine was seen. A backup it sends still moves the time forward (registry#204).

  Scenario: Renaming a machine leaves its last-seen time alone, and a backup still moves it
    Given a running registry
    And the user "alice" is signed in
    And alice has registered her laptop
    When alice renames her laptop to "old-laptop" from another machine
    Then her laptop is named "old-laptop" and its last-seen time has not moved
    When her laptop backs up a session
    Then her laptop's last-seen time is later than before
