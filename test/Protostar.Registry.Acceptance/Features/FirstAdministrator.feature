@sign-in-key
Feature: The registry's first account administers it from the CLI at once
  As someone who has just deployed a registry
  I want the account I make first, from the CLI, to administer the registry from the CLI straight away
  So that I set the registry up without a shell on the server

  ADR 0020 makes the first account an administrator's (SignIn__FirstAccountIsAdministrator, left out here as an operator leaves it, so it is
  on). ADR 0021's administrator checks ask the same flag on the account, so the first account needs nothing more than the registry:admin sign-in.

  Scenario: The first account is told it is the administrator, gets the scope, and administers
    Given a new registry that offers a password and GitHub, with the first account as its administrator
    When "zoe" signs in to the CLI as the registry's first account
    Then "zoe" is told she is an administrator
    And "zoe" can sign in to the CLI with the registry:admin scope
    When "yan" signs in to the CLI after her
    Then "yan" is told he is not an administrator
    And "yan" signing in to the CLI asking for the registry:admin scope is sent "access_denied"
