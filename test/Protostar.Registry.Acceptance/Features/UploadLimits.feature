@object-store
Feature: Upload limits are settings the registry serves and enforces
  As an operator running the registry behind a front door that takes smaller requests, such as AWS Lambda's 6 MB
  I want to lower every upload limit and have clients told
  So that a client sizes its requests to fit, and one that does not is refused with a problem instead of a broken request

  Each upload limit is a setting under UploadLimits (registry#254, ADR 0015), today's bound by default, and served in
  /v1/meta's limits: memoryRequestBytes, transcriptChunkBytes, skillRequestBytes and configurationRequestBytes. A body over
  its route's limit is refused with 413 and a problem before it is read when it says its length, and by the server's body
  size limit, which follows the setting, when it does not. RegistryAnswers.feature pins the defaults: unset, every limit
  is the bound the registry always had.

  Rule: a lowered limit is served, and enforced on its route

    Scenario: The meta serves the lowered limits
      Given a running registry whose upload limits are all 65536 bytes
      When a client asks the registry for its meta
      Then the meta's limits are
        | limit                        | value  |
        | memoryFileBytes              | 262144 |
        | memoryFilesPerRequest        | 100    |
        | memoryRequestBytes           | 65536  |
        | memoryPathLength             | 500    |
        | transcriptKeyPrefixMinLength | 4      |
        | transcriptChunkBytes         | 65536  |
        | skillRequestBytes            | 65536  |
        | configurationRequestBytes    | 65536  |

    Scenario Outline: <upload> over its lowered limit is refused with 413 and a problem, and one under it is taken
      Given a running registry whose upload limits are all 65536 bytes
      And the user "alice" is signed in
      When alice sends <upload> of 100 KiB
      Then it is refused with 413 and a problem of type "<type>"
      And alice has stored no <upload>
      When alice sends <upload> of 16 KiB
      Then it is taken

      Examples:
        | upload                 | type                                                   |
        | a memory push          | https://tools.ietf.org/html/rfc9110#section-15.5.14    |
        | a transcript chunk     | https://tools.ietf.org/html/rfc9110#section-15.5.14    |
        | a skill push           | https://tools.ietf.org/html/rfc9110#section-15.5.14    |
        | a bulk skill push      | https://tools.ietf.org/html/rfc9110#section-15.5.14    |
        | a configuration push   | https://protostar.dev/problems/configuration-too-large |
        | a snapshot push        | https://protostar.dev/problems/configuration-too-large |

    Scenario Outline: <upload> that does not say its length is cut off at its lowered limit by the server
      Given a running registry on Kestrel whose upload limits are all 65536 bytes
      And the user "alice" is signed in
      When alice sends <upload> of 100 KiB without a length
      Then it is refused with 413
      And alice has stored no <upload>

      Examples:
        | upload             |
        | a memory push      |
        | a transcript chunk |
        | a skill push       |
