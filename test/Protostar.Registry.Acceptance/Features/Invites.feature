Feature: A registry that needs an invite makes an account only for someone who has one
  As someone who runs a registry for people I choose
  I want a GitHub sign-in to make an account only with an invite, and each invite to make one
  So that nobody I did not invite has an account, or leaves anything in my registry

  GitHub__Registration=invite (ADR 0017 section 3, registry#282). GitHub's own answers are served in place of the internet; the
  state, the cookies, the callback, the pages and the commands are the real ones.

  Rule: without an invite there is no account and nothing is stored, whichever way the sign-in came

    Scenario Outline: Someone who was not invited
      Given a registry that needs an invite
      When "mallory", who has no account, <signs in>
      Then she is told that the GitHub account "mallory" has no account and that none was made
      And the registry holds what it held before, and her browser is not signed in

      Examples:
        | signs in                                                                |
        | signs in to the CLI                                                     |
        | is asked to sign in by claude.ai                                        |
        | cancels at GitHub, and tries again from the page                        |
        | tries again in another browser from the page of a callback              |
        | opens the page of invites                                               |
        | starts the CLI's sign-in with a cookie from before accounts were made   |
        | is asked to sign in by claude.ai with a cookie from before accounts were made |

    Scenario: Someone who was not invited, in 8 browsers on two instances at once
      Given a registry that needs an invite, on two instances
      When "mallory" signs in in 8 browsers at once
      Then none of them is signed in
      And the registry has 0 accounts

    Scenario: Someone who has an account never needs an invite
      Given a registry that anyone can join
      And "alice" has joined it
      When the registry is restarted, needing an invite
      Then "alice" signs in to the CLI, in a new browser and with her cookie from before
      When "alice" signs in with an invite
      Then the invite can still be used
      And the registry has 1 account

  Rule: one invite makes one account

    Scenario: The CLI's sign-in goes on where it was, with an invite
      Given a registry that needs an invite
      And an invite
      When "bob" signs in to the CLI, is told that he needs an invite, and pastes it there
      Then the CLI is sent a code for the request it was waiting with
      And the invite was used by "bob", who is not an administrator

    Scenario Outline: 8 people use one invite at once, on two instances
      Given a registry that needs an invite, on two instances
      And <an invite>
      When 8 people sign in with it at once
      Then one of them is signed in, and the others are told that it was already used
      And the registry has 1 account, which the invite says used it

      Examples:
        | an invite                      |
        | an invite                      |
        | an invite for an administrator |

    Scenario: One person uses one invite in 8 browsers at once
      Given a registry that needs an invite, on two instances
      And an invite
      When "bob" signs in with it in 8 browsers at once
      Then every one of them is signed in
      And the registry has 1 account, which the invite says used it

    Scenario Outline: An invite that does not work is refused on the page, before GitHub
      Given a registry that needs an invite
      And <an invite that does not work>
      When "bob" opens the join page and gives it
      Then the page says "<why>", beside what he gave
      And the registry has <accounts> accounts

      Examples:
        | an invite that does not work  | why                                          | accounts |
        | an invite that was used       | This invite was already used.                | 1        |
        | an invite that was revoked    | This invite was revoked.                     | 1        |
        | an invite that has expired    | This invite has expired.                     | 0        |
        | an invite nobody made         | This is not an invite this registry made.    | 0        |

    Scenario Outline: An invite that stops working while its owner is at GitHub makes no account
      Given a registry <that>
      And an invite
      And "bob" has given it and is at GitHub
      When it <stops working>
      And "bob" comes back from GitHub
      Then he is told that the GitHub account "bob" has no account, and "<why>"

      Examples:
        | that                  | stops working | why                           |
        | that needs an invite  | is revoked    | This invite was revoked.      |
        | that needs an invite  | expires       | This invite has expired.      |
        | that anyone can join  | is revoked    | This invite was revoked.      |

  Rule: the code is nowhere but in the invite's link and the forms

    Scenario: Trying again after GitHub did not finish keeps the invite
      Given a registry that needs an invite
      And an invite
      And "bob" has given it and is at GitHub
      When he presses Cancel at GitHub, and tries again from the page
      Then he is signed in
      And the invite was used by "bob", who is not an administrator

    Scenario: The address of a callback does not give the invite away
      Given a registry that needs an invite
      And an invite
      And "bob" has given it and is at GitHub
      When someone who read the callback's address in a log opens it
      Then the page they are shown has no invite in it, and asks for one
      And the invite can still be used

    Scenario Outline: The code is in no address, log, telemetry, cookie or table
      Given a registry <with> that logs everything, exports its telemetry and needs an invite
      And an invite
      When "bob" joins with it from the join page
      Then no address, log line, console line, exported telemetry, cookie or table has the code

      Examples:
        | with                  |
        | with a sign-in key    |
        | without a sign-in key |

  Rule: administrators invite, and nobody else

    Scenario: An administrator invites someone, and revokes an invite
      Given a registry that needs an invite
      And "ada" has joined as an administrator
      When "ada" makes an invite on the page of invites
      Then the page shows its link once, and lists it as not used
      When "bob" joins with that link
      Then the page of invites says that "bob" joined with it
      When "ada" makes another invite and revokes it
      Then nobody can join with it

    Scenario: Someone who is not an administrator can neither see, make nor revoke invites
      Given a registry that needs an invite
      And "ada" has joined as an administrator
      And "bob" has joined
      And an invite
      Then the page of invites, making one and revoking one are refused to "bob"
      And a form without the page's token, or with another browser's, does nothing for "ada"
      And the invite can still be used

  Rule: whoever runs the registry can always make an administrator

    Scenario: The first account
      Given a registry that needs an invite
      Then its log says how to make the first administrator's invite
      When the operator runs "create-invite --admin --url https://registry.example.com"
      Then the command prints a link at "https://registry.example.com/join#" to standard output, and nothing else there
      And the code is not among what it says or logs
      When "ada" joins with that link
      Then "ada" is an administrator

    Scenario Outline: Where the link points
      Given a registry that needs an invite
      When the operator runs "create-invite" with "<setting>" set to "<value>"
      Then the command prints <what> to standard output, and nothing else there

      Examples:
        | setting           | value                         | what                                          |
        | PublicOrigin      | https://registry.example.com  | a link at "https://registry.example.com/join#" |
        | OpenIddict:Issuer | https://registry.example.com/ | a link at "https://registry.example.com/join#" |
        | PublicOrigin      |                               | a code alone                                  |

    Scenario Outline: A command that is not understood changes nothing
      Given a registry that needs an invite
      When the operator runs "<command>"
      Then the command exits 1, saying "Nothing was changed. Usage: "
      And the registry has no invite

      Examples:
        | command                          |
        | create-invite --administrator    |
        | create-invite --url example.com  |
        | create-invite --url              |
        | make-admin                       |
        | make-admin --admin               |

    Scenario: An account that exists is made an administrator's
      Given a registry that anyone can join
      And "alice" has joined it
      When the operator runs "make-admin ALICE"
      Then the command exits 0, saying "alice"
      And "alice" is an administrator
      When the operator runs "make-admin nobody"
      Then the command exits 1, saying "No account is known by that name or id."

    Scenario: A name that two accounts have makes neither an administrator
      Given a registry that anyone can join
      And "alice" has joined it
      And someone else on GitHub took the name "alice" and joined it
      When the operator runs "make-admin alice"
      Then the command exits 1, saying "More than one account is known by that name"
      And no account is an administrator
      When the operator runs make-admin with the id of the second
      Then only the second is an administrator

    Scenario: What create-invite exports has neither the code nor the link
      Given a registry that needs an invite
      When the operator runs "create-invite --admin --url https://canary.example.com" with a collector
      Then the command prints a link at "https://canary.example.com/join#" to standard output, and nothing else there
      And the collector has the command's trace "Command.create-invite" and its span "InviteService.MakeForOperator", and nowhere "canary" or an invite's code

    Scenario: What make-admin exports does not have the account it was given
      Given a registry that anyone can join
      And "canary" has joined it
      When the operator runs "make-admin canary" with a collector
      Then the command exits 0, saying "canary"
      And the collector has the command's trace "Command.make-admin" and its span "AccountService.MakeAdministrator", and nowhere "canary" or an invite's code

    Scenario Outline: Nor when the command crashes on the database
      Given a registry that needs an invite
      When the operator runs "<command>" with a collector and the table "<table>" missing
      Then the command crashed, which the collector has as "The <name> command failed."
      And the collector has the command's trace "Command.<name>" and its span "<span>", and nowhere "canary" or an invite's code

      Examples:
        | command                                        | table   | name          | span                             |
        | create-invite --url https://canary.example.com | Invites | create-invite | InviteService.MakeForOperator    |
        | make-admin canary                              | Users   | make-admin    | AccountService.MakeAdministrator |

  Rule: with a sign-in key, a code is made with it

    Scenario: An invite made on one instance works on another, and one made without the key does not
      Given a registry with a sign-in key that needs an invite, on two instances
      And an invite
      And an invite the operator made without the sign-in key
      Then the second instance takes the first and not the second
