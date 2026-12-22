@sign-in-key
Feature: Where passkeys cannot work, someone with an invite joins with a password the registry makes, and only that password signs in
  As someone who runs a registry at an address that cannot have passkeys, such as an IP address on my home network
  I want the people I invite to sign in with a password the registry makes for them, and get back in when they lose it
  So that nobody needs a GitHub account or a host name, and nobody can guess their way into an account

  ADR 0017 section 2 (registry#298). The password is 128 random bits, shown once, meant for a password manager. Only its SHA-256 is
  kept, and it is looked up by that alone: there is no user name, no lockout and no counter. With SignIn__Key it carries a tag, so a
  made-up one is refused without the database. These registries have neither SignIn__Providers nor a GitHub app, and no fixed
  address, so the address chooses the password (ProductionSignIn.feature has the other addresses).

  Rule: an invite makes an account with a password, shown once, which signs in

    Scenario: The CLI's sign-in goes on where it was, through joining with a password
      Given a registry that offers a password
      And an invite
      When "carol" starts the CLI's sign-in, joins with the invite and a password, and signs in with the form that shows it
      Then the CLI is sent a code for the request "carol" was waiting with
      And the invite was used by "carol", who has a password, 8 recovery codes, no passkey and no GitHub account
      And her password is on no page she can open again

    Scenario: The password signs in in another browser, typed in small letters without its dashes
      Given a registry that offers a password
      And "carol" has joined with a password
      When "carol" signs in in a new browser with her password, typed in small letters without its dashes
      Then that browser is signed in as "carol"

  Rule: nothing but her password signs in, and nobody is told who has an account

    Scenario Outline: What is not her password signs nobody in and changes nothing
      Given a registry that offers a password
      And "carol" has joined with a password
      When someone types <what> as a password
      Then the sign-in page says "<says>", and nobody is signed in
      And the registry holds what it held before

      Examples:
        | what                                                   | says                                              |
        | a password nobody made                                 | is not a password of this registry's              |
        | a password of the right length without a tag          | is not a password of this registry's              |
        | carol's password with one character changed            | is not a password of this registry's              |
        | one of carol's recovery codes                          | is not a password of this registry's              |
        | carol's password, in a form from another browser's page | did not come from the page this browser was shown |
        | carol's password, posted without the page's form       | did not come from the page this browser was shown |
        | nothing                                                | Type or paste your password first                 |

    Scenario Outline: Someone without an invite that works gets no account
      Given a registry that offers a password and GitHub, and needs an invite
      And <an invite>
      When "mallory" tries to join with it and a password
      Then she is told "<says>"
      And the registry holds what it held before, and her browser is not signed in

      Examples:
        | an invite                   | says                                        |
        | an invite nobody made       | This is not an invite this registry made    |
        | an invite that was used     | This invite was already used                |
        | an invite that was revoked  | This invite was revoked                     |

    Scenario: A name another account has is refused, and the invite is kept
      Given a registry that offers a password
      And "carol" has joined with a password
      And an invite
      When "dave" joins with it with a password, calling himself "CAROL"
      Then the page says "Another account here has that name", beside the name
      And the invite can still be used

  Rule: a recovery code gets her a new password, and the one she lost stops working

    Scenario: After a recovery code she makes a new password, and only the new one signs in
      Given a registry that offers a password
      And "carol" has joined with a password
      When "carol" uses one of her recovery codes in a new browser, typed in small letters without its dashes
      Then that browser is at carol's account page, which says she used a recovery code and asks for a new password
      When she makes a new password there, and signs in with the form that shows it
      Then that browser is signed in as "carol"
      And her old password signs nobody in, and her new one signs in
      And carol has 7 recovery codes left

    Scenario: The operator's recovery link gets her a new password too
      Given a registry that offers a password
      And "carol" has joined with a password
      When the operator runs "create-recovery-link carol"
      Then the command prints the link's code alone, as the registry has no fixed address
      When "carol" opens the link in a new browser and signs in with it
      Then that browser is at carol's account page, which says she used a recovery code and asks for a new password
      When she makes a new password there, and signs in with the form that shows it
      Then her old password signs nobody in, and her new one signs in

    Scenario: Eleven minutes after signing in she signs in again before she can make a new password
      Given a registry that offers a password
      And "carol" has joined with a password
      When 11 minutes pass
      Then making a new password is refused, and her password still signs in

  Rule: a registry that does not offer a password is as it was

    Scenario: The password addresses are not there, and no page asks for a password
      Given a registry that offers passkeys and GitHub, and needs an invite
      Then every password address answers 404
      And neither the sign-in page nor the join page asks for a password

  Rule: a password is in no log, span or address

    Scenario: Joining, signing in, a forged password and a new one leave no trace of a password
      Given a registry with a sign-in key that offers a password, logs everything and exports its telemetry
      And an invite
      When "Zebulon-Quill" joins with it with a password, signs in with it in a new browser, someone forges one, and she makes a new one
      Then no address, log line, console line or exported telemetry has either password
