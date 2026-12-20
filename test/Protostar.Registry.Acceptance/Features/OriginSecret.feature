Feature: A registry with an origin secret answers only what came through its front door
  As someone running the registry on an address anyone can reach, such as a Lambda function URL behind CloudFront
  I want requests without the secret my front door adds to be refused before they cost anything
  So that nobody can go around it, or keep my paused database awake by trying

  The front door sends the secret in the Protostar-Origin-Secret header (registry#268, ADR 0015). The registry reaches its
  database here through a relay that counts connections, with pooling off, so "opened no database connection" is counted.

  Scenario: Only a request with the right secret is answered
    Given a running registry whose origin secret is "right-secret"
    Then requests are answered by what they present as the origin secret
      | presented                  | status |
      | right-secret               | 200    |
      | wrong-secret               | 403    |
      | right-secret-and-more      | 403    |
      | right                      | 403    |
      |                            | 403    |
      | right-secret, right-secret | 403    |
      | right-secret, wrong-secret | 403    |

  Scenario: While the secret is rotated, the new and the old value both work
    Given a running registry whose origin secret is "new-secret", and was "old-secret"
    Then requests are answered by what they present as the origin secret
      | presented              | status |
      | new-secret             | 200    |
      | old-secret             | 200    |
      | new-secret, old-secret | 403    |
      | other-secret           | 403    |

  Scenario: A refused request gets a bare 403, its body is not read and no database connection is opened
    Given a running registry whose origin secret is "right-secret"
    When these requests arrive without the origin secret, each with a forged browser cookie, a token and a body
      | method | path                              |
      | GET    | /health                           |
      | GET    | /v1/meta                          |
      | GET    | /v1/skills                        |
      | POST   | /v1/memory                        |
      | POST   | /v1/telemetry/v1/traces           |
      | POST   | /connect/token                    |
      | GET    | /connect/authorize                |
      | GET    | /signin-github                    |
      | POST   | /mcp                              |
      | GET    | /.well-known/openid-configuration |
      | GET    | /no-such-page                     |
      | GET    | /alive/                           |
      | GET    | /ALIVE                            |
      | GET    | /alive/x                          |
      | GET    | //alive                           |
    Then each was answered 403 with no body and nothing saying why
    And none of their bodies were read
    And the registry opened no database connection for them
    But the same requests with the origin secret are let through, and do read bodies and open database connections

  Scenario: The readiness check answers without the secret, and cannot be used to reach the database
    Given a running registry whose origin secret is "right-secret"
    When the readiness check on "/alive" arrives without the origin secret, with a forged browser cookie and a token
    Then it was answered 200
    And the registry opened no database connection for it

  Scenario: Without an origin secret, nothing is checked
    Given a running registry with no origin secret
    Then requests are answered by what they present as the origin secret
      | presented    | status |
      |              | 200    |
      | wrong-secret | 200    |
    And "/health" answers 200 without the origin secret

  Scenario Outline: A registry whose origin secret is set but empty does not start
    When a registry is started with the origin secret setting "<setting>" set to "<value>"
    Then it did not start, and the error names "<names>"

    Examples:
      | setting               | value | names                  |
      | OriginSecret:Current  |       | OriginSecret__Current  |
      | OriginSecret:Current  | \t    | OriginSecret__Current  |
      | OriginSecret:Previous | old   | OriginSecret__Previous |

  Scenario: The secret is not in the logs, the telemetry or the API document
    Given a running registry on Kestrel with an origin secret, logging everything and exporting its telemetry
    When a request with the origin secret, one with the previous one and one with a wrong one are sent to it
    Then the telemetry holds the three requests
    And neither the logs, the console nor the telemetry hold any of the three values
    And the API document holds neither accepted value
