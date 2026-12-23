@sign-in-key
Feature: An administrator closes an account when somebody leaves, and opens it again
  As the administrator of a registry that more than one person uses
  I want to close the account of somebody who leaves, and open it again if they come back
  So that only the network does not stand between a former colleague and the registry, and nothing they kept there is lost

  ADR 0022 (registry#315). A closed account keeps its data and its ways in, and nothing signs in to it: no passkey, password, GitHub,
  recovery code or recovery link. Everything it already holds stops at once, because every credential's account is looked up on each
  request, not only at sign-in. Closing also ends its sign-ins and tokens, so opening it again brings none of them back. A registry always
  keeps one open administrator. The browser is played as in Invites.feature, Passkeys.feature, Passwords.feature and Recovery.feature.

  Rule: nothing signs in to a closed account, and none of its ways in is used up

    Scenario: A passkey, a recovery code, a recovery link, a password and GitHub each sign nobody in to a closed account
      Given a registry with a sign-in key that offers passkeys, a password and GitHub
      And "ada" has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope
      And "carol" has joined with a passkey
      And the operator has made a recovery link for "carol"
      And "dave" has joined with a password
      And "erin" has joined with GitHub
      When "ada" closes the account of "carol"
      And "ada" closes the account of "dave"
      And "ada" closes the account of "erin"
      Then carol's passkey signs nobody in, and the page says "This account is closed"
      And carol's recovery code signs nobody in, the page says "closed this account", and it is not used up
      And the recovery link signs nobody in, and the page says "closed this account"
      And dave's password signs nobody in, and the page says "closed this account"
      And signing in with GitHub as "erin" is answered 403, saying "This account is closed", and her browser is not signed in
      And an administrator's recovery link for "carol" is refused with 409 "account-closed"

  Rule: what a closed account already holds stops working at once

    Scenario: Closing ends the browser, the CLI's access and refresh tokens, an access token and an MCP client, and only that account's
      Given a registry with a sign-in key that offers passkeys, a password and GitHub
      And "ada" has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope
      And "carol" and "dave" have each joined with a passkey, signed in to the CLI and an MCP client, and made an access token
      When "ada" closes the account of "carol"
      Then carol's browser is signed out, her CLI's refresh token and access token are refused, and so is her access token
      And carol's MCP client is refused
      And dave's browser, refresh token, CLI access token and access token all still work
      And dave's MCP client still works

    Scenario: On a registry without recovery, nothing ends a client's sign-in, and a closed account's tokens are still refused at once
      Given a registry with a sign-in key that offers GitHub only, open to anyone with GitHub
      And "ada" has joined with GitHub as an administrator, and signed in to the CLI with the registry:admin scope
      And "carol" has joined with GitHub, and signed in to the CLI and an MCP client
      And a request made with carol's CLI access token is answered
      When "ada" closes the account of "carol"
      Then a request made with carol's CLI access token is refused with 401, saying "is closed"
      And carol's CLI refresh token is refused with "invalid_grant"
      And carol's MCP client is refused

  Rule: closing is not a delete, and an account opened again signs in again

    Scenario: An account opened again has what it had, and signs in again, while what it held before it was closed stays ended
      Given a registry with a sign-in key that offers passkeys, a password and GitHub
      And "ada" has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope
      And "carol" and "dave" have each joined with a passkey, signed in to the CLI and an MCP client, and made an access token
      And carol has pushed a skill called "notes"
      When "ada" closes the account of "carol"
      Then the accounts list "carol" as closed, and "dave" as open
      And carol's skill "notes" is still in the registry
      When "ada" opens the account of "carol" again
      Then the accounts list "carol" as open
      And carol's passkey signs her in again, and her new CLI sign-in reads her skill "notes"
      And carol's CLI access token, refresh token and access token from before stay refused
      And opening carol's account again changes nothing, and so does closing an account twice

    Scenario: Closing or opening an account nobody has is answered 404
      Given a registry with a sign-in key that offers passkeys, a password and GitHub
      And "ada" has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope
      Then closing an account nobody has is answered 404 "unknown-account", and so is opening one

  Rule: a registry always keeps one open administrator

    Scenario: The last open administrator cannot be closed, and a closed administrator is not counted
      Given a registry with a sign-in key that offers passkeys, a password and GitHub
      And "ada" has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope
      And "carol" has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope
      When "ada" closes the account of "carol"
      Then "ada" closing her own account is answered 409 "last-administrator", and it stays open
      And "ada" can take administering away from the closed "carol"
      And carol's CLI sign-in with the registry:admin scope is refused

  Rule: the operator closes and opens accounts too

    Scenario: The operator closes an account and opens it again
      Given a registry with a sign-in key that offers passkeys, a password and GitHub
      And "ada" has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope
      And "carol" has joined with a passkey
      When the operator runs "close-account carol"
      Then the command exits 0, saying "is closed"
      And carol's passkey signs nobody in, and the page says "This account is closed"
      And the accounts list "carol" as closed, and "ada" as open
      When the operator runs "create-recovery-link carol"
      Then the command exits 1, saying "Run reopen-account first"
      When the operator runs "reopen-account carol"
      Then the command exits 0, saying "is open again"
      And carol's passkey signs her in again

    Scenario Outline: A command that changes nothing
      Given a registry with a sign-in key that offers passkeys, a password and GitHub
      And "ada" has joined with a passkey as an administrator, and signed in to the CLI with the registry:admin scope
      When the operator runs "<command>"
      Then the command exits 1, saying "<says>"
      And the accounts list "ada" as open

      Examples:
        | command                | says                                                         |
        | close-account nobody   | No account is known by that name or id                       |
        | close-account          | Nothing was changed. Usage: close-account ACCOUNT            |
        | reopen-account --all   | Nothing was changed. Usage: reopen-account ACCOUNT           |
        | close-account ada      | is the registry's last open administrator                    |
