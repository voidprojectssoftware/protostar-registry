Feature: A production registry signs in over HTTPS and goes straight to GitHub
  As someone running my own registry
  I want sign-in to need no extra click and never to run over plain HTTP in production
  So that signing in is quick and my tokens cannot be read on the way

  Outside Development, GitHub is the only identity provider, so a browser with no session is sent straight to
  GitHub instead of a chooser with one button, and the authorize request it came with is carried through GitHub and
  back (registry#98). Plain HTTP is accepted only by a Development registry, and only when addressed to localhost;
  a production registry refuses it whatever host the request names.

  Scenario: A browser with no session goes from the authorize request straight to GitHub
    Given a running registry
    When a browser with no session starts the CLI's sign-in at the authorize endpoint
    Then it is redirected to GitHub's authorize page, not the registry's chooser
    And the redirect carries the original authorize request, with its PKCE challenge, to come back to

  Scenario: A production registry refuses OAuth requests over plain HTTP, even addressed to localhost
    Given a running registry
    When a client asks for the OpenID configuration over plain HTTP at "localhost"
    Then the registry refuses it as HTTPS-only

  Scenario: A production registry has no dev sign-in, with or without a dev user
    Given a running registry
    When a browser asks to sign in with the provider "dev"
    Then the registry answers 400 that it knows no identity provider "dev"
    When a browser asks to sign in with the provider "dev" as the dev user "priya"
    Then the registry answers 400 that it knows no identity provider "dev"
    And the sign-in chooser offers no dev sign-in
