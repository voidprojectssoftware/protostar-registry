Feature: The registry builds its schema on an empty database
  As an operator deploying the registry for the first time
  I want it to create its tables when it starts
  So that a new deployment needs nothing but an empty database

  The registry applies its EF Core migrations at startup, before it serves (registry#61). An empty database is the
  expected case on a first deployment, not a fault, so the first start logs no errors (registry#69).

  Scenario: Starting against an empty database applies every migration
    Given an empty database
    When the registry starts against it
    Then every migration the registry ships is applied
    And the registry logged no errors while starting
    And the model has no changes that lack a migration
    And the registry reports itself healthy

  Rule: an older registry never runs on a schema a newer one made (registry#140)

    EF applies the migrations a build knows and ignores the rest, so an older build would run silently on a schema it
    does not understand. The registry compares the database's migrations with its own before it migrates.

    Scenario: A database a newer registry migrated is refused and left as it was
      Given a database the registry has migrated and stored a user in
      And the database records a migration this build does not know, "29991231000000_FromTheFuture"
      When the registry starts against it
      Then the registry refuses to start, naming "29991231000000_FromTheFuture"
      And the database is exactly as it was before the start

    Scenario: A database behind this build is brought up to date
      Given a database migrated only to this build's first migration
      When the registry starts against it
      Then every migration the registry ships is applied
      And the registry logged no errors while starting
      And the registry reports itself healthy
