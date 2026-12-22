@sign-in-key
Feature: A registry that signs people in with GitHub is upgraded with no step
  As someone who runs a registry, and as someone who uses it
  I want an upgrade to leave every account, sign-in and token as it was
  So that nobody notices it, and nobody loses what they keep there

  An account no longer needs a GitHub id, and the browser's sign-in cookie names the registry's own account (ADR 0017
  sections 1 and 5, registry#280). A cookie from the release before names only the GitHub id. Here the database is put back to
  that release's schema and the cookie is made in its shape; scripts/upgrade-test.sh does the same with that release's real
  image. GitHub's own two answers (the token and the profile) are served in place of the internet, and the rest of the GitHub
  sign-in is the real one.

  Rule: whoever signed in before the upgrade is still signed in, as the same account

    Background:
      Given a registry of the release before, where "alice" signed in with GitHub and pushed the skill "reviewer"
      And the registry has been upgraded with no change to its settings

    Scenario: Her browser gets a code with the cookie from before, without going to GitHub
      When her browser, with the cookie from before, starts the CLI's sign-in
      Then the CLI is signed in as the same account, with the same claims
      And her new token reads the skill "reviewer"
      And the registry has 1 account

    Scenario: The tokens her CLI holds go on working
      Then her access token from before reads the skill "reviewer"
      When her CLI refreshes with the refresh token from before
      Then the CLI is signed in as the same account, with the same claims

    Scenario: A new browser goes straight to GitHub and comes back to the same account
      When she signs in to the CLI with GitHub in a new browser
      Then the CLI is signed in as the same account, with the same claims
      And the registry has 1 account

    Scenario: A new name on GitHub is taken over, on the same account
      When she renames herself "alice-new" on GitHub and signs in to the CLI in a new browser
      Then the CLI is signed in as the same account, now called "alice-new"
      And her browser, already signed in from then on, still gives the name "alice-new"

    Scenario: Anyone with a GitHub account can still join
      When "bob" signs in to the CLI with GitHub in a new browser
      Then the CLI is signed in as another account, called "bob"
      And the registry has 2 accounts

    Scenario: She approves claude.ai with the cookie from before
      When her browser, with the cookie from before, approves claude.ai
      Then claude.ai is sent a code for the same account
      And her browser's page of approved clients lists claude.ai

    Scenario: Someone who joins in several browsers at the same moment gets one account
      When someone new signs in with GitHub in 8 browsers at once
      Then every one of those browsers is signed in
      And the registry has 2 accounts

  Rule: the release before keeps working beside this one while a deploy replaces it

    Scenario: An account the release before makes after the migration is the same account here
      Given a registry that signs people in with GitHub
      And an instance of the release before, still serving, has made an account for "carol"
      When her browser, with the cookie from before, starts the CLI's sign-in
      Then the CLI is signed in as the account the other instance made, called "carol"
      And the registry has 1 account

    Scenario: A CLI signed in on the release before is still told its GitHub login here
      Given a registry that signs people in with GitHub
      When "carol" signs in to the CLI with GitHub in a new browser
      And her account is as the release before stores it
      Then her CLI is told she is "carol", with the GitHub login "carol"

    Scenario: A cookie from this release still says to the release before who signed in
      Given a registry that signs people in with GitHub
      When "carol" signs in to the CLI with GitHub in a new browser
      Then her cookie has her GitHub id where the release before reads it, and names her registry account beside it

  Rule: an account needs no GitHub id

    Scenario: Accounts without GitHub sign in, and no GitHub login is made up for them
      Given a registry that signs people in with GitHub
      And two accounts without GitHub, "dana" and "erik"
      When the browser of "dana", signed in without GitHub, starts the CLI's sign-in
      Then the CLI is signed in as "dana", with no GitHub login
      And the registry has 2 accounts

    Scenario: A cookie for an account that does not exist is no sign-in
      Given a registry that signs people in with GitHub
      When a browser whose account is gone starts the CLI's sign-in
      Then it is sent to GitHub to sign in
      And the registry has 0 accounts
