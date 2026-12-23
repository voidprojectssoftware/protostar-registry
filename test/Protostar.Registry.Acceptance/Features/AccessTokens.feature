Feature: A container signs in with an access token
  As a developer running an agent in a container
  I want to give it a token that can do what I allow, for as long as I allow
  So that it can sync with no browser, and a leaked token does limited harm

  Access tokens are the registry's own credentials (ADR 0006, protostar-cli#158). A read-only one fails closed: an
  endpoint refuses it unless it is marked as readable.

  Background:
    Given a running registry
    And the users "alice" and "bob" are signed in

  Scenario: A token acts as the user who made it, and as nobody else
    Given alice has created the access token "ci"
    And bob has pushed the skill "bobs-own"
    When alice's token "ci" pushes the skill "from-ci"
    Then alice's skills are "from-ci"
    And alice's token "ci" sees the skills "from-ci"
    And bob's skills are "bobs-own"

  Scenario: A token lives 90 days unless asked otherwise, and never without end
    Given alice has created the access token "ci"
    Then alice's token "ci" expires in 90 days
    And alice creating a token named "long" for 366 days is refused with 400
    And alice creating a token named "none" for 0 days is refused with 400
    And alice creating a token named "../up" for 1 days is refused with 400

  # The classification of every endpoint the registry maps. A new endpoint fails this scenario until it is added here:
  # read (changes nothing, read-only tokens may call it), write, signed-in (no access token may), admin (only a signed-in client with
  # registry:admin, from an administrator's account: Administration.feature), or public (no
  # credential is looked at, or the OAuth protocol's own). /mcp is "tools": every access token is let in, and each tool it
  # serves is classified read or write in McpEndpoint.feature, where a read-only token is refused every write tool.
  Scenario: A read-only token is refused by every endpoint that is not marked as readable
    Given alice has created the access token "ci"
    And alice has created the read-only access token "viewer"
    Then the registry maps exactly these endpoints
      | method | route                                        | class     |
      | GET    | /v1/access-tokens                            | signed-in |
      | POST   | /v1/access-tokens                            | signed-in |
      | DELETE | /v1/access-tokens/{id:guid}                  | signed-in |
      | GET    | /v1/client-consents                          | signed-in |
      | DELETE | /v1/client-consents/{id}                     | signed-in |
      | GET    | /v1/access-tokens/current                    | read      |
      | GET    | /v1/account                                  | read      |
      | GET    | /v1/accounts                                 | admin     |
      | PUT    | /v1/accounts/{id:guid}/administrator         | admin     |
      | DELETE | /v1/accounts/{id:guid}/administrator         | admin     |
      | POST   | /v1/accounts/{id:guid}/recovery-link         | admin     |
      | PUT    | /v1/accounts/{id:guid}/closed                | admin     |
      | DELETE | /v1/accounts/{id:guid}/closed                | admin     |
      | GET    | /v1/invites                                  | admin     |
      | POST   | /v1/invites                                  | admin     |
      | DELETE | /v1/invites/{id:guid}                        | admin     |
      | GET    | /v1/agents                                   | read      |
      | POST   | /v1/agents                                   | write     |
      | DELETE | /v1/agents/{name}                            | write     |
      | GET    | /v1/agents/{id:guid}                         | read      |
      | GET    | /v1/agents/{id:guid}/delete-preview          | read      |
      | GET    | /v1/agents/lookup                            | read      |
      | GET    | /v1/agents/template                          | read      |
      | DELETE | /v1/agents/{id:guid}                         | write     |
      | POST   | /v1/agents/{id:guid}/rename                  | write     |
      | GET    | /v1/agents/{name}/content                    | read      |
      | GET    | /v1/agents/{name}/delete-preview             | read      |
      | POST   | /v1/agents/{name}/rename                     | write     |
      | GET    | /v1/agents/{name}/versions                   | read      |
      | GET    | /v1/clusters                                 | read      |
      | POST   | /v1/clusters                                 | write     |
      | DELETE | /v1/clusters/{name}                          | write     |
      | GET    | /v1/clusters/{name}                          | read      |
      | GET    | /v1/clusters/{name}/delete-preview           | read      |
      | GET    | /v1/clusters/{name}/coverage                 | read      |
      | POST   | /v1/clusters/{name}/members                  | write     |
      | POST   | /v1/clusters/{name}/members/remove           | write     |
      | POST   | /v1/clusters/{name}/rename                   | write     |
      | GET    | /v1/configurations                           | read      |
      | POST   | /v1/configurations                           | write     |
      | DELETE | /v1/configurations/{name}                    | write     |
      | GET    | /v1/configurations/{name}/content            | read      |
      | POST   | /v1/configurations/{name}/rename             | write     |
      | GET    | /v1/machines                                 | read      |
      | PUT    | /v1/machines/{machineId:guid}                | write     |
      | GET    | /v1/memories                                 | read      |
      | GET    | /v1/memories/{id:guid}                       | read      |
      | PUT    | /v1/memories/{id:guid}                       | write     |
      | DELETE | /v1/memories/{id:guid}                       | write     |
      | POST   | /v1/memories/{id:guid}/move                  | write     |
      | POST   | /v1/memories/relations                       | read      |
      | GET    | /v1/memories/template                        | read      |
      | GET    | /v1/memory                                   | read      |
      | POST   | /v1/memory                                   | write     |
      | GET    | /v1/memory/{projectId:guid}                  | read      |
      | GET    | /v1/memory/{projectId:guid}/content          | read      |
      | PUT    | /v1/memory/{projectId:guid}/files            | write     |
      | DELETE | /v1/memory/{projectId:guid}/files            | write     |
      | GET    | /v1/memory/{projectId:guid}/files/delete-preview | read  |
      | POST   | /v1/memory/{projectId:guid}/pulled           | write     |
      | GET    | /v1/projects                                 | read      |
      | GET    | /v1/projects/{project}                       | read      |
      | PATCH  | /v1/projects/{project}                       | write     |
      | POST   | /v1/projects/link                            | write     |
      | POST   | /v1/projects/lookup                          | read      |
      | POST   | /v1/projects/resolve                         | read      |
      | POST   | /v1/projects/unlink                          | write     |
      | GET    | /v1/search                                   | read      |
      | GET    | /v1/secret-patterns                          | read      |
      | GET    | /v1/skills                                   | read      |
      | POST   | /v1/skills                                   | write     |
      | POST   | /v1/skills/bulk                              | write     |
      | DELETE | /v1/skills/{name}                            | write     |
      | GET    | /v1/skills/{name}/delete-preview             | read      |
      | GET    | /v1/skills/{id:guid}                         | read      |
      | GET    | /v1/skills/{id:guid}/delete-preview          | read      |
      | GET    | /v1/skills/lookup                            | read      |
      | GET    | /v1/skills/template                          | read      |
      | DELETE | /v1/skills/{id:guid}                         | write     |
      | POST   | /v1/skills/{id:guid}/rename                  | write     |
      | GET    | /v1/skills/{name}/files                      | read      |
      | POST   | /v1/skills/{name}/rename                     | write     |
      | GET    | /v1/skills/{name}/versions                   | read      |
      | GET    | /v1/snapshots                                | read      |
      | POST   | /v1/snapshots                                | write     |
      | POST   | /v1/snapshots/diff                           | read      |
      | DELETE | /v1/snapshots/{id:guid}                      | write     |
      | GET    | /v1/snapshots/{id:guid}                      | read      |
      | GET    | /v1/snapshots/{machineId:guid}/content       | read      |
      | POST   | /v1/sync-state                               | read      |
      | POST   | /v1/telemetry/v1/logs                        | read      |
      | POST   | /v1/telemetry/v1/traces                      | read      |
      | GET    | /v1/transcripts                              | read      |
      | POST   | /v1/transcripts/lookup                       | read      |
      | DELETE | /v1/transcripts/{harness}/{key}              | write     |
      | GET    | /v1/transcripts/{harness}/{key}              | read      |
      | PUT    | /v1/transcripts/{harness}/{key}              | write     |
      | GET    | /v1/transcripts/{harness}/{key}/agents       | read      |
      | GET    | /v1/transcripts/{harness}/{key}/content      | read      |
      | GET    | /v1/transcripts/{harness}/{key}/delete-preview | read    |
      | POST   | /v1/transcripts/{harness}/{key}/content      | write     |
      | POST   | /v1/transcripts/{harness}/{key}/ended        | write     |
      | GET    | /v1/transcripts/{harness}/{key}/skills       | read      |
      | DELETE | /v1/transcripts/{id:guid}                    | write     |
      | GET    | /v1/transcripts/{id:guid}                    | read      |
      | GET    | /v1/transcripts/{id:guid}/agents             | read      |
      | GET    | /v1/transcripts/{id:guid}/delete-preview     | read      |
      | GET    | /v1/transcripts/{id:guid}/content            | read      |
      | GET    | /v1/transcripts/{id:guid}/skills             | read      |
      | POST   | /mcp                                         | tools     |
      | GET    | /v1/meta                                     | public    |
      | ANY    | /health                                      | public    |
      | ANY    | /alive                                       | public    |
      | GET    | /connect/authorize                           | public    |
      | POST   | /connect/authorize                           | public    |
      | GET    | /connect/logout                              | public    |
      | POST   | /connect/logout                              | public    |
      | POST   | /connect/token                               | public    |
      | GET    | /connect/userinfo                            | public    |
      | POST   | /connect/userinfo                            | public    |
      | GET    | /login                                       | public    |
      | GET    | /login/challenge                             | public    |
      | POST   | /login/passkey/options                       | public    |
      | POST   | /login/passkey                               | public    |
      | POST   | /login/password                              | public    |
      | GET    | /recover                                     | public    |
      | POST   | /recover                                     | public    |
      | GET    | /account                                     | public    |
      | POST   | /account/passkeys/options                    | public    |
      | POST   | /account/passkeys                            | public    |
      | POST   | /account/passkeys/{id:guid}/rename           | public    |
      | POST   | /account/passkeys/{id:guid}/remove           | public    |
      | POST   | /account/passkeys/remove-others              | public    |
      | POST   | /account/recovery-codes                      | public    |
      | POST   | /account/password                            | public    |
      | GET    | /assets/pages.css                            | public    |
      | GET    | /assets/pages.js                             | public    |
      | GET    | /join                                        | public    |
      | POST   | /join                                        | public    |
      | GET    | /join/done                                   | public    |
      | POST   | /join/name                                   | public    |
      | POST   | /join/passkey/options                        | public    |
      | POST   | /join/passkey                                | public    |
      | POST   | /join/password                               | public    |
      | GET    | /invites                                     | public    |
      | POST   | /invites                                     | public    |
      | POST   | /invites/{id:guid}/revoke                    | public    |
      | GET    | /client-consents                             | public    |
      | POST   | /client-consents/{id}/revoke                 | public    |
    And alice's token "viewer" is refused as read-only by every "write" endpoint
    And alice's token "viewer" is let in by every "read" endpoint
    And alice's token "viewer" is let in by every "tools" endpoint
    And alice's token "ci" is let in by every "write" endpoint
    And alice's token "ci" is refused as a token by every "signed-in" endpoint
    And alice's token "viewer" is refused by every "signed-in" endpoint
    And alice's token "ci" is refused as a token by every "admin" endpoint
    And alice's token "viewer" is refused by every "admin" endpoint

  Scenario: The sign-in endpoints do not take an access token
    Given alice has created the access token "ci"
    Then asking who is signed in with alice's token "ci" is refused
    And starting a sign-in with alice's token "ci" sends the browser to sign in

  Scenario: A read-only token resolves a folder to its project and leaves no trace
    Given alice has backed up memory of a repository
    And alice has created the read-only access token "viewer"
    When alice's token "viewer" resolves that repository and one the registry has never seen
    Then the first is alice's project and the second has none
    And the registry holds as many projects, project keys and machines as before

  Scenario: A revoked, an expired and an unknown token get the same answer
    Given alice has created the access token "revoked"
    And alice has created the access token "expired"
    And alice revokes the token "revoked"
    And alice's token "expired" reaches its expiry
    Then alice's tokens "revoked" and "expired" and an unknown one are refused with the same 401

  Scenario: One user cannot see or revoke another's tokens
    Given alice has created the access token "ci"
    Then bob's token list is empty
    And bob revoking alice's token "ci" is refused with 404
    And alice's token "ci" still works

  Scenario: A token replaced under the same name is the same machine
    Given alice has created the access token "ci"
    Then alice creating another token named "ci" is refused with 409
    When alice revokes the token "ci"
    And alice creates the access token "ci" again
    Then the new token "ci" has the old one's machine
    When alice's token "ci" reaches its expiry
    And alice creates the access token "ci" again
    Then the new token "ci" has the old one's machine

  Scenario: The value is shown once and only its hash is kept
    Given alice has created the access token "ci"
    And alice's token "ci" pushes the skill "from-ci"
    Then alice's token list has "ci" without its value
    And no row of the access token table holds the value of "ci"
    And the registry has not logged the value of "ci"
