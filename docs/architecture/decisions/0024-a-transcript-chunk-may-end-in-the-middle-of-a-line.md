# 0024. A transcript chunk may end in the middle of a line, and every reader sees whole lines

- **Status:** Accepted 2026-12-24
- **Date:** 2026-12-24
- **Issue:** registry#343, following [ADR 0014](0014-transcript-chunks-are-stored-as-zstd.md) and [ADR 0015](0015-the-registry-runs-on-aws-lambda.md)

## Context

On the owner's first full backup with CLI 0.20.0 against the hosted registry, four transcripts failed with "A line at byte N is too
large for this registry, which takes at most 3.8 MB in one request, compressed". They are long subagent transcripts (80 to 111 MB)
with a line, a tool result holding a base64 image or a large file read, that does not fit one request even compressed. They stayed
partly backed up and could never finish.

The hosted function takes at most 6 MB per request (Lambda's payload limit), so its `/v1/meta` serves `transcriptChunkBytes`
4,000,000 as sent (ADR 0015). Until now every chunk had to end with a newline, because the registry parsed each chunk on its own as
it arrived (`ClaudeCodeTranscriptParser`, `TranscriptSummary`), and every reader that parses, indexes or redacts read one chunk at a
time. So the CLI cut only between lines, and a line whose compressed size is over the limit could not be sent at all.

registry#343 weighed two ways out. Sending only oversized chunks straight to S3 through a presigned `PUT` adds a second upload path,
ownership checks and cleanup of abandoned uploads, and does nothing for a self-hosted registry behind a proxy with a body limit. The
orchestrator chose the other: a chunk may end mid-line.

## Decision

**A chunk may end anywhere. The registry stores it as sent, carries the line it leaves unfinished, and parses that line with the chunk
that ends it. Every reader that parses, indexes or redacts reads a chunk as the whole lines that end in it.**

### The wire

- `/v1/meta` lists the capability `mid-line-chunks`. A CLI that sees it may cut a transcript wherever its request limit falls; one
  that does not see it (an older registry) keeps cutting at newlines, and a line too large for that registry stays unsendable there.
- Nothing else about the append changes: the same route, `revision` and `offset`, `X-Content-SHA256`, the 16 MiB uncompressed bound
  and the `409` with the position to resume from. `length` counts every stored byte, the unfinished line's included, so a client
  resumes from `length` as before, wherever the last chunk ended. Cut points need not repeat after an interruption.
- A chunk that ends at a newline is read exactly as before, so an older CLI works unchanged.

### What is stored

- The unfinished line's bytes are not kept anywhere new: they are ordinary chunk bytes in ordinary blobs. Two columns record where
  lines stand:
  - `Transcripts.PendingLineBytes`: how many bytes at the end of the current revision belong to a line no chunk has ended yet.
  - `TranscriptChunks.CarriedBytes`: how many bytes before the chunk's offset belong to the line the chunk continues, fixed when it is
    appended. A reader that starts at a chunk reads that many stored bytes before it to have its first line whole.
- A new revision starts with nothing carried. Compaction changes where a chunk's bytes live, never its offset, length or
  `CarriedBytes`, so nothing about lines changes when chunks are compacted.

### How a chunk is read as lines

`TranscriptLines.Advance` is the one definition, used by the append, reprocessing and every read:

- A chunk's lines are the line it completes (the carried bytes, then its bytes up to its first newline), then every line that starts
  and ends inside it. What follows its last newline is carried on. A chunk with no newline completes nothing: it adds no facts to the
  summary and its search entry is empty, and the chunk that ends its line indexes that line.
- The append (`TranscriptService.AppendAsync`) reads the carried range (`Transcript.CarriedLineFor`) back from the chunks that hold it,
  only when the new chunk holds a newline, then hands the domain the joined lines (`Transcript.Append(..., ChunkLines)`), which refuses
  lines read with the wrong number of carried bytes. Readers going through a transcript in order carry the line from chunk to chunk;
  a reader that starts in the middle reads the chunk's `CarriedBytes` first (`TranscriptLineReader`). Both give the same lines for the
  same chunk, so a rebuilt summary equals the one the appends built.
- An unfinished last line is not a line yet: it is not parsed, not indexed and not shown in session history. The raw download includes
  it, and the redacted download writes it redacted, without a newline, as it is in the file.

### A line of tens or hundreds of MB

A line of up to 16 MiB (`LineAssembler.MaxWholeLineBytes`, the chunk bound) is read whole, as every line was before. Only a line carried
across chunks can be longer. Past 16 MiB the reader stops holding the line and streams it through `LineSlimmer`, which keeps the line's
JSON structure and short strings and cuts every string longer than 64 KiB back to just after its last space within the first 64 KiB,
then writes `[protostar: N bytes left out]`. Base64 keeps only the marker; a long prompt keeps its first words. A slimmed line that is
still over 16 MiB (a vast array of numbers, a line that is not JSON) becomes `{"type":"protostar-line-left-out","bytes":N}`, which the
parsers count as a line and otherwise ignore. Cutting after a space never splits an escape or a UTF-8 character, and never leaves a
word half kept, so a secret is kept whole for the redactor or not at all. Whether a line is slimmed depends only on its length, never on
where it was cut. The stored bytes are never changed: the raw download gives the line back byte for byte.

Peak memory when the chunk that ends a 100 MB line arrives, on top of the host, is bounded by the chunk size, not the line:

| What | At most |
| --- | --- |
| The request body as sent | 4 MB here (`transcriptChunkBytes`) |
| The chunk decompressed, and its copy | 2 x 16 MiB |
| One stored blob being read back, compressed and decoded (`StoredChunkReader`) | about 16 MiB + 32 MiB of buffer |
| The carried line, held whole until 16 MiB, then slimmed (one 64 KiB string buffer and its output) | 32 MiB of buffer while whole, then the slimmed line |
| The joined lines handed to the parser, and the parser's document | 16 MiB + about 16 MiB |

That is under 160 MiB in the worst case and about 80 MiB for a base64 line, whether the line is 20 MB, 100 MB or 1 GB, against the
hosted function's 1024 MB. The cost that does grow with the line is time: the append that ends a 100 MB line reads the line's earlier
chunks back from the object store once (about 25 blobs at 4 MB each), a second or two. Every other append reads nothing back.

### Every reader of stored chunks

| Reader | What it does now |
| --- | --- |
| Append (`TranscriptService.AppendAsync`, `Transcript.Append`) | Parses the whole lines a chunk ends, reading the carried range back first |
| Search indexing as a chunk arrives (`IndexAppendedChunk`) | Indexes the text of the lines the chunk ends, so a cut line is indexed once, whole |
| Reprocessing: summary rebuild and re-indexing (`TranscriptReprocessor`) | Reads through `TranscriptLineReader`, in order for a rebuild, from `CarriedBytes` for one chunk missing its entries, and for chunks that arrived during a rebuild |
| Session history and MCP `get_session` (`SessionHistoryService` via `ReadRedactedLinesAsync`) | Reads whole lines through `TranscriptLineReader`; leaves an unfinished last line out |
| Redacted download (`GET .../content?redacted=true`, `CopyContentAsync`) | Redacts whole lines through `TranscriptLineReader`; writes an unfinished last line redacted, without a newline |
| Raw download (`GET .../content`, `sessions show` read-back, restore, verification) | Unchanged: the chunks' bytes back to back were always the file |
| Compaction (`TranscriptCompactor`, `CompactingSessions`) | Unchanged: it moves bytes, checks each chunk's SHA-256, and keeps every row's offset, length and `CarriedBytes` |
| Orphan blob sweep (`OrphanChunkBlobSweep`) | Unchanged: the unfinished line is in ordinary chunk blobs, so there is no new kind of blob to find or keep |
| Deletion (`TranscriptService.DeleteAsync`) | Unchanged: it deletes every chunk row and blob, the unfinished line's included |
| Search backfill, object store ownership sample | Unchanged: they read keys and rows, never content |

### The migration

`MidLineChunks` adds two columns and nothing else: `Transcripts.PendingLineBytes` and `TranscriptChunks.CarriedBytes`, both
`bigint NOT NULL DEFAULT 0`. 0 is right for every existing row, since every stored chunk ended at a newline, so there is no backfill and
no blob key moves. As with every migration, an instance of the release before it stops compacting and sweeping once it sees it
(`BlobDeletionGuard`).

## Consequences

- A transcript of any line length backs up against any registry that lists `mid-line-chunks`, at any request limit.
- A line over 16 MiB is summarized, searched and shown slimmed: a prompt longer than 64 KiB on such a line is searchable by its first
  64 KiB only, and the bulk of a huge tool result is not searchable (tool results were never indexed). The redacted download of such a
  line shows it slimmed, the raw download whole.
- An unfinished line waits for the chunk that ends it. A file whose last line never gets a newline keeps that line out of summaries,
  search and history; the raw download still has it.
- The CLI half (protostar-cli): when `/v1/meta` lists `mid-line-chunks`, cut a chunk wherever the limit as sent falls, a line longer
  than one request included, and resume from the registry's `length` as now; otherwise keep cutting at newlines.
- During a deploy, an instance of the release before this one that takes an append to a transcript whose last chunk ended mid-line
  (which only a new CLI, told the capability by a new instance, can leave) parses that chunk alone and does not update
  `PendingLineBytes`. A later chunk is then parsed from the wrong start, and its summary counts a malformed line until the summary is
  next rebuilt, which reads the stored bytes in order and gets it right. The stored bytes are right whatever happens. A Lambda deploy switches versions at once and a compose
  deploy replaces the one container, so the window is a request or two; this ADR accepts it rather than adding a second release.
