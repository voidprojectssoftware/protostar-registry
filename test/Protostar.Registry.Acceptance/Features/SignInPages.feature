Feature: Every page of a sign-in is safe to show, and a sign-in that GitHub did not finish says what to do next
  As someone signing in to a registry
  I want its pages to hold nothing another site could use, and a page I can act on when something goes wrong
  So that I can trust the pages, and a slip at GitHub does not make me start over

  The pages share one Content-Security-Policy, which allows nothing inline, one style file and one script file (ADR 0017
  section 9, registry#281). A callback from GitHub that fails gets a page. When the sign-in's sealed state opens, that page offers to try
  again with the request that was waiting, so the CLI's sign-in goes on where it was. GitHub's own answers are served in place of
  the internet; the state, the cookies, the callback and the pages are the real ones.

  Rule: every page has the strict policy, holds nothing inline, is never cached or framed, and finds its files

    Scenario Outline: A page without a sign-in
      Given a registry whose GitHub is served here
      When a browser opens "<address>"
      Then it is shown a page with the status <status> and the heading "<heading>"
      And the page is as strict as every page of the registry

      Examples:
        | address                                             | status | heading                        |
        | /login                                              | 200    | protostar                      |
        | /login?returnUrl=%2F%22%3E%3Cscript%3Ealert(1)%3C/script%3E  | 200    | protostar                      |
        | /login/challenge?provider=<script>alert(1)</script> | 400    | Choose another way to sign in  |
        | /signin-github                                      | 400    | Start the sign-in again        |
        | /join                                               | 200    | Join this registry             |
        | /join?returnUrl=%2F%22%3E%3Cscript%3Ealert(1)%3C/script%3E  | 200    | Join this registry             |

    Scenario: The pages of an approval
      Given a registry whose GitHub is served here
      And "alice" is signed in to the registry in her browser
      When claude.ai asks her browser for a sign-in
      Then it is shown a page with the status 200 and the heading "Allow claude.ai to use your registry?"
      And the page is as strict as every page of the registry
      When she answers with a form that is not from this sign-in
      Then it is shown a page with the status 400 and the heading "Start again"
      And the page is as strict as every page of the registry
      When she approves claude.ai and opens her approved clients
      Then it is shown a page with the status 200 and the heading "Approved clients"
      And the page is as strict as every page of the registry

    Scenario: The pages of joining and inviting
      Given a registry that needs an invite, whose GitHub is served here
      When someone called "<b>mallory</b>" on GitHub signs in without an invite
      Then it is shown a page with the status 403 and the heading "You need an invite"
      And the page is as strict as every page of the registry
      When a browser gives the join page "<script>alert(1)</script>" as an invite
      Then it is shown a page with the status 400 and the heading "Join this registry"
      And the page is as strict as every page of the registry
      When "alice" joins with an administrator's invite
      Then it is shown a page with the status 200 and the heading "You have an account"
      And the page is as strict as every page of the registry
      When she makes an invite
      Then it is shown a page with the status 200 and the heading "Invites"
      And the page is as strict as every page of the registry
      When she makes an invite with a form that is not from this sign-in
      Then it is shown a page with the status 400 and the heading "Start again"
      And the page is as strict as every page of the registry
      When someone who joined with an invite opens the page of invites
      Then it is shown a page with the status 403 and the heading "Only administrators can invite"
      And the page is as strict as every page of the registry

    Scenario: The pages of the first account
      Given a new registry that offers passkeys, whose first account is its administrator's, whose GitHub is served here
      When a browser opens "/login?returnUrl=%2F%22%3E%3Cscript%3Ealert(1)%3C/script%3E"
      Then it is shown a page with the status 200 and the heading "protostar"
      And the page is as strict as every page of the registry
      When a browser opens "/join?returnUrl=%2F%22%3E%3Cscript%3Ealert(1)%3C/script%3E"
      Then it is shown a page with the status 200 and the heading "Make the first account"
      And the page is as strict as every page of the registry
      When a browser chooses to make the first account with a passkey
      Then it is shown a page with the status 200 and the heading "Choose your name"
      And the page is as strict as every page of the registry

    Scenario: The pages of passkeys
      Given a registry that offers passkeys and needs an invite, whose GitHub is served here
      When a browser opens "/login"
      Then it is shown a page with the status 200 and the heading "protostar"
      And the page is as strict as every page of the registry
      When a browser chooses to join with a passkey and an invite
      Then it is shown a page with the status 200 and the heading "Choose your name"
      And the page is as strict as every page of the registry
      When it calls itself "<script>alert(1)</script>"
      Then it is shown a page with the status 400 and the heading "Choose your name"
      And the page is as strict as every page of the registry
      When it calls itself "alice"
      Then it is shown a page with the status 200 and the heading "Make your passkey"
      And the page is as strict as every page of the registry
      When its device answers with something that is not a passkey
      Then it is shown a page with the status 400 and the heading "Make your passkey"
      And the page is as strict as every page of the registry
      When it answers again without asking for the options
      Then it is shown a page with the status 400 and the heading "Start joining again"
      And the page is as strict as every page of the registry
      When a browser signs in with a passkey this registry does not know
      Then it is shown a page with the status 403 and the heading "This registry does not know that passkey"
      And the page is as strict as every page of the registry
      When it signs in again without asking for the options
      Then it is shown a page with the status 400 and the heading "Start the sign-in again"
      And the page is as strict as every page of the registry

    Scenario: The pages of getting back in
      Given a registry that offers passkeys and lets anyone join with GitHub, whose GitHub is served here
      And "alice" is signed in to the registry in her browser
      When a browser opens "/account"
      Then it is shown a page with the status 200 and the heading "Your account"
      And the page is as strict as every page of the registry
      When she makes new recovery codes
      Then it is shown a page with the status 200 and the heading "Save your recovery codes"
      And the page is as strict as every page of the registry
      When she changes her account with a form that is not from this sign-in
      Then it is shown a page with the status 400 and the heading "Start again"
      And the page is as strict as every page of the registry
      When a browser opens "/recover?returnUrl=%2F%22%3E%3Cscript%3Ealert(1)%3C/script%3E"
      Then it is shown a page with the status 200 and the heading "Use a recovery code"
      And the page is as strict as every page of the registry
      When it gives the page "<script>alert(1)</script>" as a code
      Then it is shown a page with the status 400 and the heading "Use a recovery code"
      And the page is as strict as every page of the registry
      When it gives a code with a form from another browser
      Then it is shown a page with the status 400 and the heading "Start again"
      And the page is as strict as every page of the registry

    Scenario: The pages of a password
      Given a registry that offers a password and needs an invite, whose GitHub is served here
      When a browser opens "/login"
      Then it is shown a page with the status 200 and the heading "protostar"
      And the page is as strict as every page of the registry
      When it gives the sign-in page "<script>alert(1)</script>" as a password
      Then it is shown a page with the status 400 and the heading "protostar"
      And the page is as strict as every page of the registry
      When a browser chooses to join with a password and an invite
      Then it is shown a page with the status 200 and the heading "Choose your name"
      And the page is as strict as every page of the registry
      When it calls itself "<script>alert(1)</script>", to join with a password
      Then it is shown a page with the status 400 and the heading "Choose your name"
      And the page is as strict as every page of the registry
      When it calls itself "alice", to join with a password
      Then it is shown a page with the status 200 and the heading "Save your password"
      And the page is as strict as every page of the registry
      When it signs in with the form on that page
      Then it is shown a page with the status 200 and the heading "You have an account"
      And the page is as strict as every page of the registry
      When a browser opens "/account"
      Then it is shown a page with the status 200 and the heading "Your account"
      And the page is as strict as every page of the registry
      When she makes a new password
      Then it is shown a page with the status 200 and the heading "Save your password"
      And the page is as strict as every page of the registry
      When a browser opens "/recover"
      Then it is shown a page with the status 200 and the heading "Use a recovery code"
      And the page is as strict as every page of the registry

    Scenario: A request that OpenIddict refuses is plain text under the same policy
      Given a registry whose GitHub is served here
      When a browser opens "/connect/authorize?client_id=<script>alert(1)</script>&response_type=code"
      Then it is shown plain text with the status 400
      And the answer has the headers of every page of the registry

  Rule: a callback that fails shows a page, says nothing that was sent to it, and goes on with the waiting request if it can

    Scenario Outline: The CLI's sign-in fails at GitHub, and trying again finishes it
      Given a registry whose GitHub is served here
      And the CLI's sign-in has sent a browser to GitHub
      When <what happens>
      Then it is shown a page with the status <status> and the heading "<heading>"
      And the page is as strict as every page of the registry
      And the page repeats nothing of the callback's address
      When the browser tries again from that page and signs in at GitHub
      Then the CLI is sent a code for the request it was waiting with, and exchanges it

      Examples:
        | what happens                                             | status | heading                             |
        | the person presses Cancel at GitHub                      | 400    | Sign-in cancelled                   |
        | another browser opens the callback                       | 400    | This sign-in cannot be finished     |
        | GitHub answers the callback with an error                | 503    | GitHub did not finish the sign-in   |
        | GitHub cannot be reached when the browser comes back     | 503    | GitHub did not finish the sign-in   |
        | GitHub refuses the code                                  | 503    | GitHub did not finish the sign-in   |
        | GitHub gives no profile                                  | 503    | GitHub did not finish the sign-in   |

    Scenario Outline: With a sign-in key, which seals the state instead of the database's keys, the CLI's sign-in goes on as well
      Given a registry with a sign-in key, whose GitHub is served here
      And the CLI's sign-in has sent a browser to GitHub
      When <what happens>
      Then it is shown a page with the status <status> and the heading "<heading>"
      When the browser tries again from that page and signs in at GitHub
      Then the CLI is sent a code for the request it was waiting with, and exchanges it

      Examples:
        | what happens                                         | status | heading                           |
        | the person presses Cancel at GitHub                  | 400    | Sign-in cancelled                 |
        | another browser opens the callback                   | 400    | This sign-in cannot be finished   |
        | GitHub cannot be reached when the browser comes back | 503    | GitHub did not finish the sign-in |

    Scenario Outline: A callback whose state is not the registry's has nothing to go on with
      Given a registry whose GitHub is served here
      When a browser opens "<address>"
      Then it is shown a page with the status 400 and the heading "Start the sign-in again"
      And the page repeats nothing of the callback's address
      And the page links to nothing

      Examples:
        | address                                                             |
        | /signin-github?code=REPEATED                                        |
        | /signin-github?code=REPEATED&state=REPEATED                         |
        | /signin-github?error=access_denied&error_description=REPEATED       |
        | /signin-github?error=REPEATED&error_description=REPEATED&state=junk |

    Scenario Outline: The operator's log says why GitHub did not finish a sign-in, and never what a callback made up
      Given a registry that logs as a deployment does and exports its telemetry, whose GitHub is served here
      And the CLI's sign-in has sent a browser to GitHub
      When <what happens>
      Then the registry has warned about GitHub with the error code "<code>" and <exception>
      And no log record, console line or exported telemetry holds the callback's text, the code, the token or the client secret

      Examples:
        | what happens                                         | code                         | exception                |
        | GitHub answers the callback with an error            | none that is known           | no exception             |
        | GitHub cannot be reached when the browser comes back | none that is known           | an HttpRequestException  |
        | GitHub refuses the code                              | incorrect_client_credentials | an exception             |
        | GitHub gives no profile                              | none that is known           | an HttpRequestException  |

    Scenario: A registry with another way to sign in offers it as well
      Given a registry in Development, with its dev sign-in, whose GitHub is served here
      And the CLI's sign-in has chosen GitHub
      When the person presses Cancel at GitHub
      Then it is shown a page with the status 400 and the heading "Sign-in cancelled"
      When the browser chooses another way from that page, and takes the dev sign-in
      Then the CLI is sent a code for the request it was waiting with, and exchanges it
