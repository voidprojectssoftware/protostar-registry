Feature: Several instances of the registry share one database
  As a developer signing in to a registry that runs as several instances
  I want every instance to accept what another one issued to my browser
  So that my sign-in and my consent do not fail when a request lands on another instance, or after a restart

  On AWS Lambda the registry runs as many instances, and any of them answers any request (ADR 0015). The browser's sign-in
  cookie, the GitHub sign-in's correlation cookie and the consent form's antiforgery token are protected with ASP.NET Core
  Data Protection keys, which the registry keeps in its database, encrypted with the token encryption certificate. Here two
  in-process registries run over one Postgres database, and one browser's requests go to either (registry#248). The GitHub
  leg is replaced in this suite, so its correlation cookie is not exercised; it is protected with the same keys.

  Rule: a browser signed in on one instance is signed in on every other

    Scenario: The CLI's sign-in, started in a browser signed in on the first instance, gets a code from the second
      Given two registries share one database
      And "alice" has signed in with her browser on the first registry
      When her browser starts the CLI's sign-in on the second registry
      Then the second registry sends the CLI a code, without asking her to sign in again

  Rule: a consent form shown by one instance can be answered on another

    Scenario: alice approves claude.ai on the second instance, on the page the first one showed her
      Given two registries that serve claude.ai's metadata document share one database
      And "alice" has signed in with her browser on the first registry
      And the first registry has shown her the consent page for claude.ai
      When she approves on the second registry
      Then the second registry sends claude.ai a code

  Rule: the keys are kept in the database, encrypted with the token encryption certificate

    Scenario: The database holds one key, which both instances use, and never in the clear
      Given two registries share one database
      And "alice" has signed in with her browser on the first registry
      When her browser starts the CLI's sign-in on the second registry
      Then the database holds one Data Protection key
      And it is encrypted to the token encryption certificate, with no key material in the clear
