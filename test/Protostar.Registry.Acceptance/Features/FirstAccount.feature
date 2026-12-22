Feature: The first account on a registry is its administrator, and needs no invite
  As someone who has just deployed a registry
  I want the first account made on it, from the protostar CLI's sign-in, to be its administrator without an invite
  So that I set the registry up from the CLI, and invite everyone else from there

  SignIn__FirstAccountIsAdministrator, on unless it says false (ADR 0020, registry#321). Each scenario here leaves it out, as an operator does,
  unless it says otherwise. Every other feature runs with it false, as every release before it ran, so those features show that with the
  setting off nothing changed. GitHub's own answers are served in place of the internet; the pages, the callback and the saves are the real ones.

  Rule: the first account needs no invite and is the administrator's, whichever way in made it

    Scenario: The first to sign in to the CLI with GitHub, where joining needs an invite
      Given a new registry that needs an invite
      Then its log says that the first to join becomes its administrator
      When "ada" signs in to the CLI on it
      Then the CLI is sent a code for the request "ada" was waiting with
      And "ada" is an administrator
      When "bob" signs in to the CLI on it
      Then he is told that the GitHub account "bob" has no account and that none was made
      And the registry has 1 account

    Scenario: The first to join with a passkey, from the CLI's sign-in
      Given a new registry that offers passkeys
      When "ada" starts the CLI's sign-in, makes the first account with a passkey, and calls herself "ada"
      Then the CLI is sent a code for the request "ada" was waiting with
      And "ada" is an administrator
      And the join page asks "bob" for an invite

    Scenario: The first to join with a password, from the CLI's sign-in
      Given a new registry that offers a password
      When "ada" starts the CLI's sign-in and makes the first account with a password
      Then the CLI is sent a code for the request "ada" was waiting with
      And "ada" is an administrator
      And the join page asks "bob" for an invite

    Scenario: The first account made with an invite is an administrator's too, and the second is not
      Given a new registry that needs an invite
      When the operator runs "create-invite --url https://registry.example.com"
      And "bob" joins with that link
      Then "bob" is an administrator
      When "carol" joins with an invite of her own
      Then "bob" is an administrator

    Scenario: The CLI reads from userinfo that its account is the administrator
      Given a new registry that anyone can join
      When "ada" signs in through the CLI's OAuth flow, and then "bob"
      Then userinfo says that "ada" is an administrator and "bob" is not

  Rule: of first accounts made at the same moment, exactly one is the administrator

    Scenario Outline: 8 people sign in to the CLI at once on a new registry, on two instances
      Given a new registry <that>, on two instances
      When 8 people sign in to the CLI on it at once, and all reach the save before any of them saves
      Then exactly one of them has an administrator's account
      And <the others>

      Examples:
        | that                 | the others                                                         |
        | that needs an invite | the other 7 are told that they need an invite, and have no account |
        | that anyone can join | the other 7 have ordinary accounts                                 |

    Scenario: 8 people make the first account with a password at once, on two instances
      Given a new registry that offers a password, on two instances
      When 8 people make the first account with a password at once, and all reach the save before any of them saves
      Then exactly one of them has an administrator's account
      And the other 7 are told that another account was made first, and have no account

  Rule: with the setting off, the first account is an ordinary one

    Scenario: SignIn__FirstAccountIsAdministrator=false
      Given a new registry that needs an invite, where the first account is an ordinary one
      Then its log says nothing about the first account
      When "ada" signs in to the CLI on it
      Then she is told that the GitHub account "ada" has no account and that none was made
      And the join page asks "ada" for an invite
      When the operator runs "create-invite --admin --url https://registry.example.com"
      And "ada" joins with that link
      Then "ada" is an administrator

  Rule: with a sign-in key, a request that proves nothing still looks nothing up

    Scenario: A registry with a sign-in key takes its first account from GitHub, and a passkey only with an invite
      Given a new registry with a sign-in key that offers passkeys and GitHub
      Then the join page asks "bob" for an invite
      When "ada" signs in with GitHub from the sign-in page
      Then "ada" is an administrator
