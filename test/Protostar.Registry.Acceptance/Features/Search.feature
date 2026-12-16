Feature: Search finds what was said, never a secret's value
  As a developer looking for something I discussed or wrote down
  I want to search my sessions and memory by phrase
  So that I find it again, without the index ever holding a secret I pasted

  Secrets are redacted before text is indexed, so the index and its snippets hold a marker such as
  [redacted:github-token] instead of the value (registry#67). {github-token} stands for a well-formed GitHub
  token, assembled from parts by the steps, so the literal never sits in the repository for a secret scanner to flag.

  Background:
    Given a running registry
    And the user "alice" is signed in

  Scenario Outline: A phrase in a <kind> is found, a secret beside it is not
    Given alice has backed up a <kind> saying "the aurora borealis report uses token {github-token} to publish"
    When alice searches for '"aurora borealis"'
    Then the search finds her <kind>
    And the snippet marks "aurora" and "borealis" as matches
    And the snippet shows "[redacted:github-token]"
    And the snippet does not contain "{github-token}"
    When alice searches for "{github-token}"
    Then the search finds nothing

    Examples:
      | kind    |
      | session |
      | memory  |

  Scenario: A memory hit is dated by when its version was written, not by a pull another machine reported
    Given alice has backed up a memory saying "the aurora borealis report"
    And another of alice's machines has pulled that memory
    When alice searches for '"aurora borealis"'
    Then the search finds her memory
    And the hit is dated when that version was written, not when the pull was recorded

  Scenario: A memory indexed before the registry kept which version it was is dated by its version once re-indexed
    Given alice has backed up a memory saying "the aurora borealis report"
    And another of alice's machines has pulled that memory
    And its search entry was made by a registry from before it kept the version indexed
    When the search backfill runs
    And alice searches for '"aurora borealis"'
    Then the search finds her memory
    And the hit is dated when that version was written, not when the pull was recorded

  # registry#203: ts_headline reads <branch> as an HTML tag and dropped it. The snippet keeps the text verbatim, and
  # marks matches between « and » as before; a « or » in the text itself is shown as ‹ or ›, so it is never a marker.
  Scenario: A snippet keeps placeholders in angle brackets verbatim
    Given alice has backed up a session saying "first run git checkout <branch> and then implement List<T> for the parser"
    When alice searches for "checkout"
    Then the search finds her session
    And the snippet shows "git «checkout» <branch> and"
    And the snippet shows "List<T> for"
    And the snippet marks 1 match

  Scenario: A snippet keeps tags and entities in the text verbatim
    Given alice has backed up a memory saying "wrap the warning in <b>bold</b> and write &lt; for a less-than & so on every page of the guide"
    When alice searches for "bold"
    Then the search finds her memory
    And the snippet shows "<b>«bold»</b>"
    And the snippet shows "write &lt; for a less-than & so on every page"
    And the snippet marks 1 match

  Scenario: Match markers in the text itself are not read as matches
    Given alice has backed up a session saying "in the release notes the «pinned» note says » and « are quotes in French for the release"
    When alice searches for "pinned"
    Then the search finds her session
    And the snippet shows "notes the ‹«pinned»› note says › and ‹ are quotes"
    And the snippet marks 1 match
