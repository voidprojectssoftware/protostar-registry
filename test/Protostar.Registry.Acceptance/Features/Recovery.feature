@sign-in-key
Feature: Someone who lost their passkeys gets back in, and nobody gets into another person's account that way
  As someone who signs in to a registry with passkeys
  I want recovery codes, an account page for my passkeys, and an operator who can let me back in
  So that losing a device does not lose me my account, and losing a device to someone else does not lose it to them

  ADR 0017 section 4 (registry#285). Eight recovery codes are shown once, when the account is made; each signs in once, to the account
  page, which asks for a new passkey. The operator's create-recovery-link makes a link that signs in once within 24 hours, and with
  --sign-out-everywhere ends every sign-in the account has. The browser's part is played by the software authenticator of Passkeys.feature.

  Rule: a recovery code signs in once, to its own account, and asks for a new passkey

    Scenario: A code typed in small letters without its dashes signs in, and a new passkey is added beside the old one
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey
      Then her recovery codes are on no page she can open again
      When "carol" uses one of her recovery codes in a new browser, typed in small letters without its dashes
      Then that browser is at carol's account page, which says she used a recovery code and asks for a new passkey
      When she adds a passkey called "Phone" there
      Then carol has 2 passkeys, one called "Phone", and 7 recovery codes left
      And her first passkey still signs in
      And the code she used signs nobody in again

    Scenario: The CLI's sign-in goes on where it was after a recovery code and a new passkey
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey
      When "carol" starts the CLI's sign-in in a new browser, uses a recovery code, adds a passkey and continues
      Then the CLI is sent a code for carol's request

    Scenario Outline: A code that does not work signs nobody in and uses up nothing
      Given a registry with a sign-in key that offers passkeys
      And "carol" and "dave" have joined with passkeys
      When someone uses <what>
      Then the recovery page says "<says>", and nobody is signed in
      And carol's and dave's recovery codes are as they were

      Examples:
        | what                                                     | says                                              |
        | a code nobody made                                       | is not a recovery code of this registry           |
        | a code of the right length without the key's tag         | is not a recovery code of this registry           |
        | carol's code with one character changed                 | is not a recovery code of this registry           |
        | carol's code that she used already                       | This code was used already                        |
        | carol's code from the set she replaced                   | is not a recovery code of this registry           |
        | carol's code, in a form from another browser's page      | Start again                                       |
        | carol's code, posted without the page's form             | Start again                                       |
        | a link the operator made for carol more than 24 hours ago | is more than 24 hours old                        |
        | a link the operator made for carol before a newer one    | is not a recovery code of this registry           |
        | nothing                                                  | Type or paste one of your recovery codes first    |

    Scenario: 8 browsers use one code at once, on two instances
      Given a registry with a sign-in key that offers passkeys, on two instances
      And "carol" has joined with a passkey
      When 8 browsers use one of carol's codes at once
      Then one of them is signed in to carol's account, and the others are told that it was used already
      And carol has 7 recovery codes left

  Rule: the last way in to an account is never removed

    Scenario: The only passkey has no button to remove it, and a form that removes it anyway is refused
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey
      When carol opens her account page
      Then it has no button that removes her passkey
      When she sends the form that removes it anyway
      Then the page says "it would leave your account with no way in", and carol has 1 passkey that signs in

    Scenario: Two tabs each remove one of the last two passkeys at once
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey, and added another called "Phone"
      When she removes each of her two passkeys in two tabs at once
      Then one tab removed one, the other is told that her passkeys changed in another tab, and carol has 1 passkey that signs in

    Scenario: After a recovery code, removing every other passkey leaves only the new one
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey, and added another called "Phone"
      When "carol" uses a recovery code in a new browser, adds a passkey called "New" and removes every other passkey
      Then carol has 1 passkey, called "New", and it signs in
      And neither of her old passkeys signs in

    Scenario: An account has at most 20 passkeys
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey, and added 19 more
      When carol opens her account page
      Then it says that an account can have 20 passkeys, and has no button that adds one
      And asking for the options of another is refused with "too-many-passkeys"

    Scenario Outline: A passkey's name
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey
      When she renames her passkey "<name>"
      Then the page answers <status>, and her passkey is called "<called>"

      Examples:
        | name                                                          | status | called                   |
        | <b>Laptop</b>                                                 | 302    | <b>Laptop</b>            |
        | an exceedingly long name that nobody would ever type, not really, never | 400    |                          |

  Rule: a change needs a sign-in less than ten minutes old, and a cookie from before says nothing of when it signed in

    Scenario: Eleven minutes after signing in, every change is refused until she signs in again
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey, and added another called "Phone"
      When 11 minutes pass
      Then carol's account page asks her to sign in again
      And removing a passkey, renaming one, adding one, removing every other one and making new codes are each refused, and change nothing
      When she signs in again with her passkey
      Then she can rename it "Laptop"

    Scenario: A cookie made by the release before changes nothing
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey, and added another called "Phone"
      When carol's browser has a cookie as the release before made it
      Then carol's account page asks her to sign in again
      And removing a passkey, renaming one, adding one, removing every other one and making new codes are each refused, and change nothing

  Rule: the operator's recovery link signs in once within 24 hours, and can end every sign-in the account has

    Scenario: The operator's link signs in once
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey
      When the operator runs "create-recovery-link carol"
      Then the command prints a recovery link at "https://localhost/recover#" to standard output, and nothing else there
      When "carol" opens the link in a new browser and signs in with it
      Then that browser is at carol's account page, which says she used a recovery code and asks for a new passkey
      And the link signs nobody in again

    Scenario: The command's telemetry has neither the link nor the account it was given
      Given a registry with a sign-in key that offers passkeys
      And "Zebulon-Quill" has joined with a passkey
      When the operator runs "create-recovery-link Zebulon-Quill" with a collector
      Then the collector has the command's trace "Command.create-recovery-link" and its span "RecoveryService.MakeLinkForOperator", and nowhere "Zebulon" or an invite's code

    Scenario Outline: A recovery link the operator cannot make
      Given a registry with a sign-in key that offers passkeys
      And "carol" has joined with a passkey
      When the operator runs "<command>"
      Then the command exits 1, saying "<says>"
      And the registry has no recovery link

      Examples:
        | command                                         | says                                          |
        | create-recovery-link nobody                     | No account is known by that name or id        |
        | create-recovery-link                            | Nothing was changed. Usage: create-recovery-link ACCOUNT |
        | create-recovery-link carol --sign-out-somewhere | Nothing was changed. Usage: create-recovery-link ACCOUNT |

    Scenario: --sign-out-everywhere ends the account's browsers, client sign-ins and access tokens, and only that account's
      Given a registry with a sign-in key that offers passkeys
      And "carol" and "dave" have each joined with a passkey, signed in to the CLI and made an access token
      When the operator runs "create-recovery-link carol --sign-out-everywhere"
      Then the command prints a recovery link, saying "Signed out everywhere"
      And carol's browser is signed out, her CLI's refresh token and access token are refused, and so is her access token
      And dave's browser, refresh token, CLI access token and access token all still work
      And carol signs in with the link in her old browser, and her old cookie, tokens and access token stay refused

  Rule: a registry that does not offer passkeys is as it was

    Scenario: The recovery and account addresses are not there, and the command refuses
      Given a registry that anyone can join
      Then every recovery and account address answers 404
      And the sign-in page does not mention recovery
      When the operator runs "create-recovery-link carol"
      Then the command exits 1, saying "This registry does not offer passkeys"

  Rule: a recovery code or link is in no log, span or address

    Scenario: Joining, using a code, a forged code and an operator's link leave no trace of a code
      Given a registry with a sign-in key that offers passkeys, logs everything and exports its telemetry
      And an invite
      When "Zebulon-Quill" joins with it with a passkey, uses a recovery code in a new browser, someone forges one, and the operator makes a link for her that she uses
      Then no address, log line, console line or exported telemetry has a recovery code or link
