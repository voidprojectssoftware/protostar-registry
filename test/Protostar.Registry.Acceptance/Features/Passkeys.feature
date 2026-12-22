@sign-in-key
Feature: Someone with an invite joins with a passkey, and only that passkey signs in to the account
  As someone who runs a registry for people I choose
  I want the people I invite to join with a passkey, and sign in with it
  So that nobody needs a GitHub account, and nobody gets into another person's account

  SignIn__Providers lists passkey (ADR 0017 sections 6 and 7, registry#284). The browser's part, navigator.credentials, is played by a
  software authenticator that does what WebAuthn says one does; the options, the sealed state, the cookies, the pages and the account are
  the registry's own. A real browser with Chromium's virtual authenticator is run outside this suite (see the pull request).

  Rule: an invite and a passkey make one account, which the passkey signs in to

    Scenario: The CLI's sign-in goes on where it was, through joining with a passkey
      Given a registry that offers passkeys and GitHub, and needs an invite
      And an invite
      When "Carol" starts the CLI's sign-in, joins with the invite and a passkey, and calls herself "Carol"
      Then the CLI is sent a code for the request "Carol" was waiting with
      And the invite was used by "Carol", who has one passkey and no GitHub account

    Scenario: claude.ai's sign-in finishes through a passkey, and its next request passes straight through
      Given a registry that offers passkeys and GitHub, and needs an invite
      And "carol" has joined with a passkey
      When claude.ai asks "carol" to sign in in a new browser, and she signs in with her passkey and approves it
      Then claude.ai is sent a code
      And claude.ai's next request is sent a code at once

    Scenario Outline: A ceremony started on one instance finishes on the other
      Given a registry <with or without> a sign-in key that offers passkeys, on two instances
      And an invite
      When "carol" joins with it, asking for the options on one instance and answering on the other
      And "carol" starts the CLI's sign-in in a new browser, asking for the options on one instance and answering on the other
      Then the CLI is sent a code for the request "carol" was waiting with

      Examples:
        | with or without |
        | with            |
        | without         |

    Scenario: 8 people make passkeys with one invite at once, on two instances
      Given a registry that offers passkeys, on two instances
      And an invite
      When 8 people make passkeys with it at once
      Then one of them joins, and the others are told that it was already used
      And the registry has 1 account and 1 passkey, and the invite says that account used it

  Rule: nobody signs in to another person's account

    Scenario Outline: A sign-in that is forged, replayed or swapped signs nobody in and changes nothing
      Given a registry that offers passkeys and GitHub, and needs an invite
      And "carol" and "dave" have joined with passkeys
      When someone signs in with <what>
      Then the page says "<says>", and nobody is signed in
      And carol's passkey is as it was

      Examples:
        | what                                                  | says                                       |
        | carol's sign-in's state altered                       | Start the sign-in again                    |
        | carol's sign-in's state and answer, after she used them | Start the sign-in again                  |
        | the state of a join, as a sign-in's                   | Start the sign-in again                    |
        | a state that is more than 5 minutes old               | Start the sign-in again                    |
        | no state                                              | Start the sign-in again                    |
        | an answer from another origin                         | That passkey could not be checked          |
        | an answer for another RP ID                           | That passkey could not be checked          |
        | an answer from a page in another site's frame         | That passkey could not be checked          |
        | an answer without user verification                   | That passkey could not be checked          |
        | an answer signed by another key                       | That passkey could not be checked          |
        | an answer whose counter went back                     | That passkey could not be checked          |
        | an answer with its signature altered                  | That passkey could not be checked          |
        | carol's passkey and dave's user handle                | This registry does not know that passkey   |
        | a user handle nobody has                              | This registry does not know that passkey   |
        | an answer that is not JSON                            | This registry does not know that passkey   |

  Rule: without an invite there is no account and nothing is stored

    Scenario Outline: A join that is forged, replayed or swapped makes no account and uses no invite
      Given a registry that offers passkeys and GitHub, and needs an invite
      And "carol" has joined with a passkey
      And an invite
      When "dave" joins with it, with <what>
      Then the page says "<says>", and "dave" is not signed in
      And the registry has 1 account and 1 passkey, and the invite can still be used

      Examples:
        | what                                       | says                                                  |
        | the join's state altered                   | Start joining again                                   |
        | the state of a sign-in, as a join's        | Start joining again                                   |
        | a state that is more than 5 minutes old    | Start joining again                                   |
        | an answer from another origin              | could not verify the passkey your device made         |
        | an answer for another RP ID                | could not verify the passkey your device made         |
        | an answer without user verification        | could not verify the passkey your device made         |
        | carol's passkey id                         | That passkey already signs in to an account here      |

    Scenario: A join's state and answer, sent again after they made an account, make no second one
      Given a registry that offers passkeys and GitHub, and needs an invite
      And an invite
      When "dave" joins with it, and sends the same state and answer again in another browser
      Then the second is told that the invite was already used, and is not signed in
      And the registry has 1 account and 1 passkey, and the invite says that account used it

    Scenario Outline: Someone without an invite that works
      Given a registry that offers passkeys and GitHub, and needs an invite
      And <an invite>
      When "mallory" tries to join with it and a passkey
      Then she is told "<says>"
      And the registry holds what it held before, and her browser is not signed in

      Examples:
        | an invite                   | says                                        |
        | an invite nobody made       | This is not an invite this registry made    |
        | an invite that was used     | This invite was already used                |
        | an invite that was revoked  | This invite was revoked                     |

    Scenario: Options for a join with a code that is not an invite's are refused, and store nothing
      Given a registry that offers passkeys and GitHub, and needs an invite
      When someone asks for the options of a join with a code that is not an invite's
      Then they are refused with "invite-unknown"
      And the registry holds what it held before, and her browser is not signed in

  Rule: a name is one account's

    Scenario Outline: A name another account has is refused, whatever its case
      Given a registry that offers passkeys and GitHub, and needs an invite
      And "Carol" has joined with a passkey
      And an invite
      When "dave" opens the invite and calls himself "<name>"
      Then the page says "<says>", beside the name

      Examples:
        | name       | says                                         |
        | cAROL      | Another account here has that name           |
        | carol-     | That name cannot be used here               |
        | Ϲarol      | That name cannot be used here               |

  Rule: a registry that does not offer passkeys is as it was

    Scenario: The passkey addresses are not there, and the sign-in page has no passkey
      Given a registry that anyone can join
      Then every passkey address answers 404
      And the sign-in page has no passkey button

  Rule: what a passkey or a stranger sends is in no log, span or address

    Scenario: A join, a sign-in and a forged answer leave no trace of what was sent
      Given a registry with a sign-in key that offers passkeys, logs everything and exports its telemetry
      And an invite
      When "Zebulon-Quill" joins with it with a passkey, signs in with it in a new browser, and someone forges an answer
      Then no address, log line, console line or exported telemetry has the invite's code, the name, a credential id, a public key or a challenge
