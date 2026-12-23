Feature: A password in a git remote's address is never stored with a session
  As a developer whose git remote's address carries a password or token
  I want the registry to keep no copy of it
  So that backing up my sessions cannot leak a credential (registry#312)

  A remote's address can carry a user part: a user name, and after it a password or token
  (https://user:token@host/owner/repo). The CLI drops it before sending; the registry drops it too before storing a
  session's project facts, for CLIs from before that, and a migration drops it from what was stored before. Projects are
  matched by the normalised remote, which never had the user part, so no session moves.

  Rule: the registry stores a session's remotes without their user part, and files the session as before

    Background:
      Given a running registry
      And the user "alice" is signed in
      And alice has a session in a full clone whose origin is "https://github.com/example/demo.git"

    Scenario Outline: An older CLI sends the user part, and a shallow clone matched by its remote keeps its project
      When alice backs up a session from a shallow clone whose origin is "<sent>"
      Then that session's stored origin is "<stored>"
      And no session's stored facts hold "<secret>"
      And that session is in the same project as the full clone

      Examples:
        | form                   | sent                                                         | stored                               | secret             |
        | HTTPS with a token     | https://alice:ghp_canaryToken123@github.com/example/demo.git | https://github.com/example/demo.git  | ghp_canaryToken123 |
        | HTTPS with a user only | https://alice@github.com/example/demo.git                    | https://github.com/example/demo.git  | alice@             |
        | SSH URL                | ssh://git@github.com:22/example/demo.git                     | ssh://github.com:22/example/demo.git | git@               |
        | scp-like               | git@github.com:example/demo.git                              | github.com:example/demo.git          | git@               |
        | no user part           | https://github.com/example/demo                              | https://github.com/example/demo      | @                  |

  Rule: upgrading drops the user part from what was stored before, and moves no session

    The migration computes the same rule in SQL. These scenarios hold the two to agree, and show the sessions stay where
    they were, including after a refile, which groups sessions by their stored facts and resolves each group again.

    Scenario: Sessions stored with a token in a remote lose it and stay in their projects
      Given a database migrated to just before the remote user part is dropped, holding alice's sessions with these origins
        | folder                 | clone   | origin                                                         |
        | /home/alice/src/demo   | full    | https://github.com/example/demo.git                            |
        | /home/alice/ci/token   | shallow | https://alice:ghp_canaryToken123@github.com/example/demo.git   |
        | /home/alice/ci/user    | shallow | https://alice@github.com/example/demo.git                      |
        | /home/alice/ci/ssh     | shallow | ssh://git@github.com:22/example/demo.git                       |
        | /home/alice/ci/scp     | shallow | git@github.com:example/demo.git                                |
        | /home/alice/ci/plain   | shallow | https://github.com/example/demo                                |
        | /home/alice/src/other  | full    | https://bot:glpat-canary456@gitlab.example.com/example/other   |
      And alice's session in "/home/alice/src/odd" was stored with these remotes
        | url                                              |
        | https://user:p%40ss@example.com:8443/a/b.git     |
        | https://x-access-token:tok@github.com            |
        | deploy@gitlab.example.com:group/sub/repo         |
        | user:pass@host.example:repo                      |
        | git@c:repo                                       |
        | https://a@b@example.com/x                        |
        | https://a@b:c@example.com/x                      |
        | /srv/git/upstream.git                            |
        | C:\\repos\\upstream.git                          |
        | file:///srv/git/upstream.git                     |
        | ssh://example.com/repo                           |
      When the registry starts against it
      Then no session's stored facts hold "ghp_canaryToken123"
      And no session's stored facts hold "glpat-canary456"
      And every stored remote is what the registry now stores for the address it held
      And every session is in the project it was in before
      And alice's shallow clones are all in the full clone's project
      When alice links "/home/alice/ci/token" to the other repo's project and unlinks it again
      Then every session is in the project it was in before
