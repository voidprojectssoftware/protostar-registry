@sign-in-key
Feature: An administrator manages the registry from the CLI
  As the administrator of a registry
  I want to invite people, see the accounts, choose the administrators, let someone back in and close an account, from the CLI
  So that I never need a shell on the server, or a browser page, to run my registry

  The administrator's API (ADR 0021, registry#322; closing an account: ADR 0022, registry#315, and ClosingAccounts.feature). Who am I is for any token. Everything else needs the CLI's sign-in with the
  registry:admin scope, which only an administrator's account is given, and the account has to be an administrator's when the
  request is made. The registry here offers a password and GitHub, and anyone with GitHub may join, so it offers recovery.

  Background:
    Given a registry that offers a password and GitHub, open to anyone with GitHub
    And "ada" is an administrator, signed in to the CLI with the registry:admin scope
    And "bob" is signed in to the CLI, and is not an administrator
    And "eve" was an administrator, signed in with the registry:admin scope, and is one no longer
    And "carol" is signed in to the CLI

  Rule: only an administrator, with the scope, administers; everyone else is refused

    Scenario: Each endpoint answers the administrator, and refuses every other caller
      Then each administrator's endpoint answers like this
        | method | route                                   | administrator | without the scope | ordinary account | former administrator | access token | no token |
        | GET    | /v1/accounts                            | 200           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
        | PUT    | /v1/accounts/{carol}/administrator      | 200           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
        | DELETE | /v1/accounts/{carol}/administrator      | 200           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
        | POST   | /v1/accounts/{carol}/recovery-link      | 201           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
        | PUT    | /v1/accounts/{carol}/closed             | 200           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
        | DELETE | /v1/accounts/{carol}/closed             | 200           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
        | GET    | /v1/invites                             | 200           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
        | POST   | /v1/invites                             | 201           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
        | DELETE | /v1/invites/{invite}                    | 204           | 403 scope         | 403 scope        | 403 administrator    | 403 token    | 401      |
      And nothing the refused callers sent changed the registry

    Scenario: Anyone asks who they are, and whether they are an administrator
      Then "ada" is told she is an administrator, with her CLI sign-in, with the registry:admin scope and with a read-only access token
      And "bob" is told he is not an administrator
      And asking who you are without a token is answered 401

    Scenario: An account that is not an administrator's is not given the scope
      When "bob" signs in to the CLI asking for the registry:admin scope
      Then the CLI is sent "access_denied" and no code

    Scenario: An MCP client cannot ask for the scope, even an administrator's
      When "ada" signs in with the MCP client asking for the registry:admin scope
      Then the client is sent no code

    Scenario: A registry whose CLI client was seeded before the scope existed gives it after a restart
      Given the registry's CLI client does not have the registry:admin scope
      When the registry is restarted
      Then "ada" can sign in to the CLI with the registry:admin scope

  Rule: an administrator invites, chooses administrators and lets people back in, through the same rules as the pages and commands

    Scenario: An administrator makes an invite for an administrator, sees it, and revokes another
      When "ada" makes an invite for an administrator
      Then the answer has the invite's link, not to be cached, and the link works
      And the invites list it as open, made by "ada", for an administrator, without its code
      When "ada" makes another invite and revokes it
      Then the invites list it as revoked
      And revoking it again is answered 409 "invite-over", and revoking an invite nobody made 404 "unknown-invite"

    Scenario: An administrator makes another one, and takes it away
      When "ada" makes "carol" an administrator
      Then "carol" is told she is an administrator
      And the accounts list "ada" and "carol" as administrators, and "bob" not
      When "ada" takes administering away from "carol"
      Then "carol" is told she is not an administrator
      And making an account nobody has an administrator is answered 404 "unknown-account"

    Scenario: An administrator makes a recovery link for an account, and signs it out everywhere
      When "ada" makes a recovery link for "carol" that signs her out everywhere
      Then the answer has the recovery link, not to be cached, and the link works
      And carol's CLI sign-in is refused from then on

  Rule: a registry always keeps one administrator

    Scenario: The last administrator cannot stop being one
      When "ada" takes administering away from "ada"
      Then it is answered 409 "last-administrator"
      And "ada" is told she is an administrator

    Scenario: Two administrators remove each other at once, 8 times
      Given "carol" is an administrator, signed in to the CLI with the registry:admin scope
      Then 8 times, when "ada" and "carol" remove each other at once, exactly one of them is removed and the other is refused

    Scenario: Two administrators close each other's accounts at once, 8 times
      Given "carol" is an administrator, signed in to the CLI with the registry:admin scope
      Then 8 times, when "ada" and "carol" close each other's accounts at once, exactly one of them is closed and the other is refused

  Rule: an invite's link and a recovery link go only to the administrator

    @logs-everything
    Scenario: The links are in no log line and no console line, with the registry logging everything
      When "ada" makes an invite for an administrator
      And "ada" makes a recovery link for "carol"
      Then the registry logged that a recovery link was made for "carol", by "ada"
      And no log line and no console line has either link or its code
