@sign-in-key
Feature: Connecting an MCP client the registry did not seed, with a consent page
  As a developer
  I want to add my registry to claude.ai as a custom connector and approve exactly what it asks for
  So that an app without the CLI can use my registry, and nobody else's app can without my say

  claude.ai signs in as a public client named by the URL of its Client ID Metadata Document, with the redirect
  https://claude.ai/api/mcp/auth_callback, PKCE with S256, resource=<registry>/mcp and offline_access (ADR 0007, registry#135).
  The registry fetches the document, and before any code is issued the signed-in user approves the client on a consent page
  naming its host, the name it gives itself, where the browser goes next and the scopes. The approval is remembered per user
  and client, and can be revoked. Documents are served here in place of the internet (ServedClientMetadataDocuments); the
  registry's own checks all run.

  Rule: the registry tells a client it can sign in without registering, as a public client, with S256 only

    Scenario: The authorization server metadata offers metadata documents to public clients, and S256 only
      Given a running registry
      Then the authorization server metadata, at both well-known paths, offers client metadata documents to public clients
      And it offers PKCE with "S256" only

  Rule: a client the registry did not seed gets a code only after the user approves it

    Scenario: claude.ai signs in once alice approves it, uses her registry, and stays signed in
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      When claude.ai starts signing "alice" in with the scope "registry:read offline_access"
      Then "alice" is shown the consent page for "claude.ai", which calls itself "Claude", sending her to "claude.ai" with the scopes "registry:read, offline_access"
      And no code has been sent to claude.ai
      When "alice" approves
      Then claude.ai is sent a code at "https://claude.ai/api/mcp/auth_callback"
      When claude.ai exchanges the code with its PKCE verifier
      Then claude.ai holds a token for the MCP endpoint with the scope "registry:read" and a refresh token
      And claude.ai's token lists the tools on the MCP endpoint
      When claude.ai refreshes its token
      Then claude.ai's token lists the tools on the MCP endpoint
      And alice's approved clients are "claude.ai" with the scopes "offline_access, registry:read"

    Scenario: A denied consent issues no code, and the next sign-in asks again
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      When claude.ai starts signing "alice" in with the scope "registry:read offline_access"
      And "alice" denies
      Then claude.ai is sent the error "access_denied" and no code
      When claude.ai starts signing "alice" in with the scope "registry:read offline_access"
      Then "alice" is shown the consent page for "claude.ai", which calls itself "Claude", sending her to "claude.ai" with the scopes "registry:read, offline_access"

    Scenario: An approved client is let through without the page, until it asks for more
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      And "alice" has approved claude.ai with the scope "registry:read offline_access"
      When claude.ai starts signing "alice" in with the scope "registry:read offline_access"
      Then claude.ai is sent a code at "https://claude.ai/api/mcp/auth_callback"
      When claude.ai starts signing "alice" in with the scope "registry offline_access"
      Then "alice" is shown the consent page for "claude.ai", which calls itself "Claude", sending her to "claude.ai" with the scopes "registry, offline_access"

    Scenario: One user's approval does not let the client in for another
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      And the user "bob" is signed in
      And "alice" has approved claude.ai with the scope "registry:read offline_access"
      When claude.ai starts signing "bob" in with the scope "registry:read offline_access"
      Then "bob" is shown the consent page for "claude.ai", which calls itself "Claude", sending her to "claude.ai" with the scopes "registry:read, offline_access"

    Scenario: An answer without the consent page's token from this sign-in is refused
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      When claude.ai starts signing "alice" in with the scope "registry:read offline_access"
      And "alice" approves with no antiforgery token
      Then the answer is refused with 400 and no code is sent
      When "alice" signs in again in the same browser and approves with the token from before
      Then the answer is refused with 400 and no code is sent
      And alice has approved no client

    Scenario: A client the registry did not seed signs in for the MCP endpoint only
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      When claude.ai starts signing "alice" in with the scope "registry:read" and no resource
      Then claude.ai is sent the error "invalid_target" and no code

  Rule: an approval can be revoked, and the client is signed out at once

    Scenario: Revoking claude.ai refuses its token and its refresh, and brings the page back
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      And "alice" has approved claude.ai with the scope "registry:read offline_access"
      And claude.ai has signed "alice" in
      When "alice" revokes claude.ai over the API
      Then claude.ai's token is answered 401 at the MCP endpoint
      And claude.ai's refresh is refused with "invalid_grant"
      And alice has approved no client
      When claude.ai starts signing "alice" in with the scope "registry:read offline_access"
      Then "alice" is shown the consent page for "claude.ai", which calls itself "Claude", sending her to "claude.ai" with the scopes "registry:read, offline_access"

    Scenario: The browser page lists and revokes approved clients
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      And "alice" has approved claude.ai with the scope "registry:read offline_access"
      Then alice's page of approved clients lists "claude.ai"
      When "alice" revokes claude.ai on the page
      Then alice has approved no client
      And alice's page of approved clients lists nothing

    Scenario: Access tokens cannot list or revoke approvals
      Given a running registry
      And the user "alice" is signed in
      And alice has created the access token "ci"
      Then listing approved clients with alice's token "ci" is answered 403

  Rule: the registry fetches a metadata document only from a public https address, and holds the client to it

    Scenario Outline: A client id the registry will not fetch from is refused, and nothing is fetched
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      When a client with the id "<client id>" starts signing "alice" in
      Then the sign-in is refused with 401 "invalid_client" in the browser
      And the registry fetched nothing

      Examples:
        | client id                                  |
        | https://127.0.0.1/client.json              |
        | https://10.1.2.3/client.json               |
        | https://192.168.0.60/client.json           |
        | https://169.254.169.254/latest/meta-data   |
        | https://[::1]/client.json                  |
        | https://[::ffff:127.0.0.1]/client.json     |
        | https://localhost/client.json              |
        | https://claude.ai/                         |
        | https://user:pw@claude.ai/client.json      |
        | https://claude.ai/a/../client.json         |

    Scenario Outline: A document the registry cannot hold the client to is refused
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      And "https://app.example/client.json" serves <document>
      When a client with the id "https://app.example/client.json" starts signing "alice" in
      Then the sign-in is refused with 401 "invalid_client" in the browser

      Examples:
        | document                                               |
        | a document naming another client id                    |
        | a document with a redirect to another host             |
        | a document with an http redirect that is not loopback  |
        | a document with no client name                         |
        | a document asking for a client secret                  |
        | a document of 6000 bytes                               |
        | a 404                                                  |
        | text that is not JSON                                  |

    Scenario: A redirect URI the document does not list exactly is refused, and the browser is not sent there
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      When claude.ai starts signing "alice" in with the redirect "https://claude.ai/api/mcp/auth_callback/elsewhere"
      Then the sign-in is refused with 400 "invalid_request" in the browser

    Scenario: A client on the user's computer is shown with a warning
      Given a running registry that serves claude.ai's metadata document
      And the user "alice" is signed in
      And "https://claude.ai/oauth/claude-code-client-metadata" serves Claude Code's document
      When Claude Code starts signing "alice" in by its metadata document on port 51234
      Then the consent page warns that any program on alice's computer could claim to be the client

  Rule: PKCE is S256 only, for every client (#151)

    Scenario Outline: A sign-in without an S256 challenge is refused
      Given a running registry
      And the user "alice" is signed in
      When the CLI starts signing "alice" in with the challenge method "<method>"
      Then the sign-in is refused with 400 "invalid_request" in the browser

      Examples:
        | method |
        | plain  |
        | none   |
