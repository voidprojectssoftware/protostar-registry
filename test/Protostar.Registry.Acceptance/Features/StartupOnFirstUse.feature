@object-store
Feature: A registry that checks on first use opens no database connection until a request needs one
  As someone paying for a database that sleeps when nobody uses it
  I want a new instance to leave it alone until a request needs it, and to check it before touching it
  So that a cold start does not wake it, and nothing is read or written that the checks at start would have protected

  Startup:Checks=first-use, for AWS Lambda (registry#287, ADR 0017 section 8). The schema check and the check that the object
  store is this database's (ADR 0016) run once, before the first connection or the first call to the store in that instance.
  The registry reaches its database here through a relay that counts connections, with pooling off, as on Lambda.

  Rule: a cold start costs no connection, and the first request that needs the database costs one more than it does later

    Scenario: What the first request to a new instance opens
      Given a database and object store the registry has used, and alice's token and browser
      Then the first request to a new instance opens this many database connections, checking at start and on first use
        | request                                           | at start | first use |
        | none                                              | 6        | 0         |
        | GET /alive                                        | 6        | 0         |
        | GET /v1/meta                                      | 6        | 0         |
        | GET /login                                        | 6        | 0         |
        | GET /.well-known/openid-configuration             | 6        | 0         |
        | GET /.well-known/jwks                             | 6        | 0         |
        | GET /v1/skills without a token                    | 6        | 0         |
        | GET /v1/skills with a made-up JWT                 | 6        | 0         |
        | POST /mcp without a token                         | 6        | 0         |
        | GET /health                                       | 7        | 2         |
        | GET /v1/skills with a made-up access token        | 7        | 2         |
        | GET /v1/projects with alice's token               | 10       | 5         |
        | GET /login with alice's cookie                    | 6        | 2         |
        | GET /login with a made-up cookie                  | 7        | 3         |
        | GET the CLI's sign-in, signed out                 | 7        | 3         |
        | GET /join                                         | 6        | 0         |
        | GET /invites signed out                           | 6        | 2         |
        | POST /join with text that is no invite            | 6        | 0         |
        | POST /join with a made-up invite                  | 7        | 2         |
        | POST /join with a made-up tagged invite           | 7        | 2         |
        | POST /join with an invite                         | 7        | 3         |

    # With SignIn__Key (registry#283) a cookie is opened, and a made-up credential refused, without the database. This registry offers
    # passkeys too (registry#284): a ceremony starts, and an answer that names no account the key made is refused, without it. So is a
    # recovery code the key did not tag, and every change on the account page from a browser that is not signed in (registry#285). It offers
    # the password the registry makes as well (registry#298): one the key did not tag, and a join with an invite it did not tag, open nothing.
    # And no request without proof opens a connection at all (registry#286): /health needs a token, a signed-out browser goes from
    # /connect/authorize to sign in before the client is looked up, and a code or refresh token that does not decrypt is refused first.
    Scenario: What it opens when the registry has a sign-in key
      Given a database and object store the registry has used with a sign-in key, and alice's token and browser
      Then the first request to a new instance opens this many database connections, checking at start and on first use
        | request                                                  | at start | first use |
        | none                                                     | 5        | 0         |
        | GET /alive                                               | 5        | 0         |
        | GET /v1/meta                                             | 5        | 0         |
        | GET /assets/pages.css                                    | 5        | 0         |
        | GET /.well-known/openid-configuration                    | 5        | 0         |
        | GET /.well-known/oauth-protected-resource/mcp            | 5        | 0         |
        | GET /health                                              | 5        | 0         |
        | GET /health with a made-up tagged access token           | 5        | 0         |
        | GET /health with alice's access token                    | 7        | 3         |
        | GET the CLI's sign-in, signed out                        | 5        | 0         |
        | GET the CLI's sign-in with a made-up cookie              | 5        | 0         |
        | GET the CLI's sign-in with alice's cookie                | 10       | 6         |
        | POST /connect/token with a made-up code                  | 5        | 0         |
        | POST /connect/token with alice's access token as a code  | 5        | 0         |
        | POST /connect/token with a made-up refresh token         | 5        | 0         |
        | POST /connect/token with alice's refresh token           | 12       | 8         |
        | GET /connect/userinfo with a made-up JWT                 | 5        | 0         |
        | GET /connect/userinfo with alice's token                 | 7        | 3         |
        | GET /connect/logout                                      | 5        | 0         |
        | GET /v1/skills without a token                           | 5        | 0         |
        | GET /v1/skills with a made-up JWT                        | 5        | 0         |
        | GET /v1/projects with alice's token                      | 10       | 6         |
        | POST /mcp without a token                                | 5        | 0         |
        | POST /mcp with a made-up JWT                             | 5        | 0         |
        | POST /mcp with alice's MCP token                         | 7        | 3         |
        | GET /login with alice's cookie                           | 5        | 0         |
        | GET /login with a made-up cookie                         | 5        | 0         |
        | GET /login with an altered cookie                        | 5        | 0         |
        | GET /signin-github with a made-up state                  | 5        | 0         |
        | GET /v1/skills with a made-up access token               | 5        | 0         |
        | GET /v1/skills with a made-up tagged access token        | 5        | 0         |
        | POST /mcp with a made-up tagged access token             | 5        | 0         |
        | GET /v1/access-tokens/current with alice's access token  | 8        | 4         |
        | GET /join                                                | 5        | 0         |
        | GET /invites signed out                                  | 5        | 0         |
        | POST /join with text that is no invite                   | 5        | 0         |
        | POST /join with a made-up invite                         | 5        | 0         |
        | POST /join with a made-up tagged invite                  | 5        | 0         |
        | POST /join with an invite                                | 6        | 2         |
        | POST /login/passkey/options                              | 5        | 0         |
        | POST /login/passkey with a made-up answer                | 5        | 0         |
        | POST /login/passkey with a made-up tagged answer         | 5        | 0         |
        | POST /join/passkey/options                               | 5        | 0         |
        | POST /join/passkey with a made-up answer                 | 5        | 0         |
        | GET /recover                                             | 5        | 0         |
        | POST /recover with text that is no code                  | 5        | 0         |
        | POST /recover with a made-up code                        | 5        | 0         |
        | POST /recover with a made-up tagged code                 | 5        | 0         |
        | POST /recover without the form's cookie                  | 5        | 0         |
        | GET /account signed out                                  | 5        | 0         |
        | GET /account with a made-up cookie                       | 5        | 0         |
        | POST /account/passkeys/options signed out                | 5        | 0         |
        | POST /account/passkeys signed out                        | 5        | 0         |
        | POST /account/passkeys/remove-others signed out          | 5        | 0         |
        | POST /account/recovery-codes signed out                  | 5        | 0         |
        | POST /account/password signed out                        | 5        | 0         |
        | POST /login/password with text that is no password       | 5        | 0         |
        | POST /login/password with a made-up password             | 5        | 0         |
        | POST /login/password with a made-up tagged password      | 5        | 0         |
        | POST /login/password without the form's cookie           | 5        | 0         |
        | POST /join/password with text that is no invite          | 5        | 0         |
        | POST /join/password with a made-up tagged invite         | 5        | 0         |

    # Listing projects opens 3 connections of its own, and checking that alice's account is open 1 more (ADR 0022).
    Scenario: Requests that arrive together share one run of the checks
      Given a database and object store the registry has used, and alice's token and browser
      And a new instance that checks on first use
      When 12 of alice's requests arrive at once
      Then all of them are answered
      And the store's marker was read once
      And the database saw 49 connections
      And none of them stays open, which would keep it awake

  Rule: with a sign-in key, a request without proof opens no connection, whatever it asks for

    # Every endpoint the registry maps, found as it serves, so a route added later cannot be left out. Each is asked without anything, with a
    # made-up cookie, a made-up signed token and a made-up access token, tagged or not.
    Scenario: Every mapped endpoint, asked without proof, opens no connection
      Given a database and object store the registry has used with a sign-in key, and alice's token and browser
      And a new instance that checks on first use
      When every mapped endpoint is asked without proof
      Then none of them was answered 5xx or refused for want of proof
      And the database saw 0 connections

    Scenario: A route that queries without asking for proof is refused, and opens nothing
      Given a database and object store the registry has used with a sign-in key, and alice's token and browser
      And a new instance that checks on first use, with a route that forgets to ask for proof
      When that route is asked without proof
      Then it is answered 401 "proof-required", and the log says a route queried without proof
      And the database saw 0 connections
      When that route is asked with alice's cookie
      Then it is answered 200

    Scenario: Without a sign-in key the same route is answered as before
      Given a database and object store the registry has used, and alice's token and browser
      And a new instance that checks on first use, with a route that forgets to ask for proof
      When that route is asked without proof
      Then it is answered 200

  Rule: everything the checks at start do is done

    Scenario: A new install, migrated as its own step, is taken and seeded by its first requests
      Given an empty database the operator has migrated, with validate and first-use set
      When a new instance that checks on first use serves it
      Then alice can sign in with the CLI, store a session and read it back
      And the database and the object store hold the same store id

    Scenario: Someone who asks while the database is still waking gets an answer once it wakes
      Given a database and object store the registry has used, and alice's token and browser
      And a new instance that checks on first use, over a database that is still waking
      When alice asks for her projects, and the database wakes once it has 1 connection waiting
      Then alice is answered

    Scenario Outline: A check that could not be completed is tried again by the next request
      Given a database and object store the registry has used, and alice's token and browser
      And a new instance that checks on first use, over a <what> that does not answer
      Then alice's request is answered 503 "registry-starting", with Retry-After
      When it answers again
      Then alice's next request is answered

      Examples:
        | what         |
        | database     |
        | object store |

  Rule: nothing touches a database or an object store the checks refuse

    Scenario Outline: Every way in is refused, nothing is written, and the log says why
      Given a database and object store the registry has used, and alice's token and browser
      And <problem>
      And a new instance that checks on first use
      When every kind of request that needs the database arrives
      Then each is answered 503 "startup-refused"
      And "/alive" and "/v1/meta" still answer 200
      And the log holds one critical line saying "<why>"
      And the database and the object store are as they were
      And all of them together opened 1 database connection
      When the problem is fixed and a minute has passed
      Then alice's next request is answered

      Examples:
        | problem                                       | why                                  |
        | a newer registry has migrated the database    | migrated by a newer registry         |
        | the database lacks a migration                | is missing 1 migration(s)            |
        | the object store belongs to another database  | belongs to another registry database |

    Scenario: A refusal stands, whoever asks
      Given a database and object store the registry has used, and alice's token and browser
      And the object store belongs to another database
      And a new instance that checks on first use
      When 12 of alice's requests arrive at once
      Then all of them are refused
      And the log holds one critical line saying "belongs to another registry database"

    Scenario: Background work is refused too
      Given a database and object store the registry has used, and alice's token and browser
      And the object store holds a blob the database does not reference
      And the object store belongs to another database
      When a new instance that checks on first use starts with its sweep, compaction and reprocessing on
      Then each of the three logs that it was refused
      And the database and the object store are as they were

    Scenario: A path nobody thought of is refused, because the connection and the store are what is shut
      Given a database and object store the registry has used, and alice's token and browser
      And the object store belongs to another database
      And a new instance that checks on first use
      Then code outside any request cannot open a connection, sync or async, or call the object store
      And the database and the object store are as they were

  Rule: only serving waits for the first use

    Scenario: The operator's commands check for themselves, whatever Startup:Checks says
      Given a database and object store the registry has used, and alice's token and browser
      And the object store belongs to another database
      When the operator runs "compact-sessions" with first-use set
      Then the command exits 1, having said "belongs to another registry database"

    Scenario: A value Startup:Checks does not take stops the registry
      When the registry is started with Startup:Checks set to "later"
      Then it does not start, and the error says "it takes start or first-use"
