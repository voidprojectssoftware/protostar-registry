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

  Rule: copies of the registry that start together migrate once, and all of them serve (registry#317)

    A deployment of several copies (two tasks of a service, Kubernetes replicas) starts them at the same moment. One
    migrates; the others wait for it, find nothing left to apply, and start. Only one copy applies each migration.

    Scenario: Four registries started together on an empty database all start
      Given an empty database
      When 4 registries start against it together
      Then every one of them started
      And every migration the registry ships is applied, by exactly one of them
      And none of them logged an error while starting

    Scenario: Four registries started together on a database behind this build all start
      Given a database migrated only to this build's first migration
      When 4 registries start against it together
      Then every one of them started
      And every migration after the first is applied, by exactly one of them
      And none of them logged an error while starting

  Rule: Database:Migrate chooses whether the registry migrates on start (registry#141)

    apply (the default) migrates as above. validate starts only when nothing is pending, for a deployment that
    migrates as its own step. off does not look at the schema, for one that manages it entirely elsewhere.

    Scenario: validate refuses a database that is behind, naming what is pending, and changes nothing
      Given a database migrated only to this build's first migration
      When the registry starts against it with Database:Migrate set to "validate"
      Then the registry refuses to start, naming every migration after the first
      And the database is exactly as it was before the start

    Scenario: validate starts on a database that is up to date
      Given a database the registry has migrated and stored a user in
      When the registry starts against it with Database:Migrate set to "validate"
      Then the registry reports itself healthy

    Scenario: validate refuses a database a newer registry migrated
      Given a database the registry has migrated and stored a user in
      And the database records a migration this build does not know, "29991231000000_FromTheFuture"
      When the registry starts against it with Database:Migrate set to "validate"
      Then the registry refuses to start, naming "29991231000000_FromTheFuture"
      And the database is exactly as it was before the start

    Scenario: off starts without looking at the schema
      Given a database the registry has migrated and stored a user in
      And the database records a migration this build does not know, "29991231000000_FromTheFuture"
      When the registry starts against it with Database:Migrate set to "off"
      Then the registry reports itself healthy
      And the database is exactly as it was before the start

    Scenario: A value Database:Migrate does not take stops the registry with one line naming the values
      Given a database the registry has migrated and stored a user in
      When the registry starts against it with Database:Migrate set to "sometimes"
      Then the registry refuses to start, naming "apply, validate or off"
      And the database is exactly as it was before the start

  Rule: the script migrate --script prints applies, and applies again with no change (registry#327)

    `migrate --script` prints EF's idempotent script for a deployment that migrates as its own step: each migration is
    wrapped in a block that checks the history table first, and the operator applies it with psql. A statement in a
    migration's own SQL that is not closed by a ';' breaks the block it is wrapped in, though the registry's own migrate
    runs it fine, so these scenarios apply every migration through the script.

    Scenario: The script for an empty database builds the whole schema
      Given an empty database
      When the operator applies what "migrate --script" prints for it with psql
      Then psql applied it without an error
      And the database records every migration the registry ships
      And "migrate --script" now says the database is up to date
      And applying the same script again with psql changes nothing

    Scenario: The script for a database at v0.12.0 brings it up to date
      Given a database migrated to "20261214114314_VersionProvenance", the last migration v0.12.0 shipped
      When the operator applies what "migrate --script" prints for it with psql
      Then psql applied it without an error
      And the database records every migration the registry ships
      And "migrate --script" now says the database is up to date
      And applying the same script again with psql changes nothing
