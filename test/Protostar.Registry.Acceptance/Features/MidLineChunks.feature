@object-store
Feature: A line longer than one request is backed up in chunks that end in the middle of it
  As a developer whose long subagent transcripts hold tool results of tens of MB on one line
  I want my CLI to cut a transcript wherever the registry's request limit falls, in the middle of a line if need be
  So that every transcript backs up fully, reads back byte for byte, and is summarized, searched and read as before

  A chunk may end in the middle of a line (registry#343, ADR 0024; capability mid-line-chunks). The registry stores every
  chunk as sent and carries the unfinished line until the chunk that ends it arrives, then parses the line whole, reading
  its start back from the chunks that hold it. Every reader that parses, indexes or redacts joins a line across the chunks
  it was cut into; a line longer than 16 MiB is read slimmed, its long strings cut back and marked, so no reader holds it
  whole. The registry here takes at most 4,000,000 bytes in one request, as the hosted one does behind Lambda's 6 MB.
  The session's second line is a prompt holding 20 MB of random base64, which zstd cannot shrink below the limit, so it can
  only go up cut into pieces. "As sent" is the zstd body; each chunk is the largest piece of the file whose body fits.

  Background:
    Given a running registry whose transcript chunks are at most 4000000 bytes as sent
    And the user "alice" is signed in
    And alice has a session whose second line is 20 MB of random base64, too large to send whole

  Rule: a transcript cut mid-line backs up fully and reads back as written

    Scenario: The session goes up in chunks cut mid-line and every read gives it back
      When alice backs up the session in chunks of at most 4000000 bytes as sent, cut wherever they fall
      Then every chunk was taken, and the long line was cut across several of them
      And downloading the session gives exactly the bytes she wrote
      And the session shows 3 lines, 3 prompts and the first prompt "before the big line"
      And reading the session redacted gives its 3 lines, the long one with its base64 left out
      And reading the session through MCP gives the prompts "before the big line", "please read zebrafish" and "after the big line"

    Scenario: The session is searchable, for the line after the long one and for the long one itself
      When alice backs up the session in chunks of at most 4000000 bytes as sent, cut wherever they fall
      Then searching for "after the big line" finds the session
      And searching for "zebrafish" finds the session

  Rule: stored chunks cut mid-line survive compaction and reprocessing

    Scenario: The session is compacted, reprocessed and re-indexed, and still reads, summarizes and searches as before
      When alice backs up the session in chunks of at most 4000000 bytes as sent, cut wherever they fall
      And the registry compacts the long session
      Then the session's chunks are stored in fewer blobs than chunks
      And downloading the session gives exactly the bytes she wrote
      And reading the session through MCP gives the prompts "before the big line", "please read zebrafish" and "after the big line"
      When the chunk that ended the long line lost its search entries, so searching for "zebrafish" finds nothing
      And the registry reprocesses the session, re-indexing 1 chunk and rebuilding 0 summaries
      Then searching for "zebrafish" finds the session
      When the session was summarized by an older registry
      And the registry reprocesses the session, re-indexing 0 chunks and rebuilding 1 summary
      Then the session shows 3 lines, 3 prompts and the first prompt "before the big line"
      And searching for "after the big line" finds the session

  Rule: an interrupted upload resumes from where the registry says it stands, in the middle of a line

    Scenario: An upload cut off in the middle of the long line resumes, with chunks cut differently, and the session is whole
      When alice sends the first 2 chunks of the session in chunks of at most 4000000 bytes as sent
      And her third chunk arrives damaged, and is refused with 400
      And she sends her second chunk again, and is refused with 409 and the position after it
      Then the registry holds the session up to the middle of the long line
      When alice resumes from the position the registry gives, in chunks of at most 2500000 bytes as sent
      Then downloading the session gives exactly the bytes she wrote
      And the session shows 3 lines, 3 prompts and the first prompt "before the big line"
      And searching for "zebrafish" finds the session

  Rule: a client that ends every chunk at a newline works as before

    Scenario: A session sent one whole line per chunk backs up, reads and searches as before
      When alice backs up a session of 3 prompts, one whole line per chunk
      Then downloading the session gives exactly the bytes she wrote
      And no chunk of the session continued a line, and none is left unfinished
      And the session shows 3 lines, 3 prompts and the first prompt "the first whole line"
      And reading the session redacted gives its 3 lines
      And searching for "the third whole line" finds the session
