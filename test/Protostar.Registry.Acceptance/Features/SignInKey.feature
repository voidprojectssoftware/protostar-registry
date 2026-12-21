Feature: A registry with a sign-in key recognises what it made without asking its database
  As someone paying for a database that sleeps when nobody uses it
  I want made-up cookies and tokens to be refused without it, and real ones to go on working
  So that a stranger cannot keep it awake, and my users notice nothing

  SignIn__Key (registry#283, ADR 0017 section 8). How many connections each request opens is counted in
  StartupOnFirstUse.feature.

  Rule: what one instance made is good on every other, and after a restart

    Scenario: alice's browser and access token, on another instance and after a restart
      Given a registry with the sign-in key "first"
      And alice has signed in with her browser and the CLI, and made the access token "ci"
      When a second instance with the same settings starts
      Then the second instance knows her browser
      And the second instance takes the access token "ci"
      When the registry is restarted with the sign-in key "first"
      Then it knows her browser
      And it takes the access token "ci"
      And no Data Protection key was ever put in the database

  Rule: turning it on for a registry with users costs them a sign-in and a new access token, and the registry says so

    Scenario: What alice made before the key, and how she gets going again
      Given a registry with no sign-in key
      And alice has signed in with her browser and the CLI, and made the access token "ci"
      When the registry is restarted with the sign-in key "first"
      Then its log warns that access tokens made without "SignIn:Key" are refused
      And her browser has to sign in again
      And the access token "ci" is refused on the API and on /mcp, with the advice to make a new one
      And her CLI is still signed in
      When she revokes the access token "ci" with her CLI and makes it again
      Then it takes the access token "ci"
      And the new access token has the machine of the old one

    Scenario: Turning it off again gives back what worked before
      Given a registry with no sign-in key
      And alice has signed in with her browser and the CLI, and made the access token "ci"
      When the registry is restarted with the sign-in key "first"
      And she makes the access token "tagged"
      And the registry is restarted with no sign-in key
      Then it knows her browser
      And it takes the access token "ci"
      And it takes the access token "tagged"

  Rule: a key that leaked is replaced at once, and only what it sealed stops working

    Scenario: The old key as the previous one
      Given a registry with the sign-in key "first"
      And alice has signed in with her browser and the CLI, and made the access token "ci"
      When the registry is restarted with the sign-in key "second", and "first" as the previous one
      Then her browser has to sign in again
      And it takes the access token "ci"
      And its log warns that access tokens made without "SignIn:Key or SignIn:PreviousKey" are refused

    Scenario: The old key gone
      Given a registry with the sign-in key "first"
      And alice has signed in with her browser and the CLI, and made the access token "ci"
      When the registry is restarted with the sign-in key "second"
      Then her browser has to sign in again
      And the access token "ci" is refused on the API and on /mcp, with the advice to make a new one

  Rule: a key that cannot work stops the registry, and no key is ever shown

    Scenario Outline: A registry whose sign-in key cannot work does not start
      When a registry is started with <setting> set to "<value>"
      Then it does not start, and the error names "<names>" and does not show "<value>"

      Examples:
        | setting            | value            | names               |
        | SignIn:Key         |                  | SignIn__Key         |
        | SignIn:Key         | not-a-key-canary | SignIn__Key         |
        | SignIn:Key         | dG9vIHNob3J0     | SignIn__Key         |
        | SignIn:PreviousKey | dG9vIHNob3J0     | SignIn__PreviousKey |

    Scenario: The keys are not in the logs, the telemetry, the answers or the API document
      Given a registry on Kestrel with a sign-in key and a previous one, logging everything and exporting its telemetry
      And alice has signed in with her browser and the CLI, and made the access token "ci"
      When her browser, the access token "ci", a made-up cookie and a made-up access token are sent to it
      Then the logs, the console and the telemetry hold those requests, and neither key nor the access token "ci"
      And the answers and the API document hold neither key
