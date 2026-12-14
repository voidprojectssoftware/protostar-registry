# 0014. Transcript chunks are stored as zstd, each chunk says how it is stored, and a transcript is compacted when events say so

- **Status:** Accepted 2026-12-14
- **Date:** 2026-12-14
- **Issue:** registry#201, following [ADR 0001](0001-object-store-for-session-transcripts.md)

## Context

The owner, 2026-12-14: "Can we also look into compression options for sessions? If we are just storing jsonl for the
sessions is there anyway to compress them in storage from the registry?"

Until now every chunk was a gzip blob: `CompressionLevel.Fastest` when the CLI sent raw bytes, the CLI's own gzip
bytes when it sent gzip. Measured on 40 real Claude Code transcripts (50 MB), gzip -1 gives 2.05x and zstd -3 over a
whole file 5.0x. Transcripts repeat whole tool results and attachments, often megabytes apart, and gzip's 32 KiB window
cannot see that. On a 16 MiB slice of one transcript (this ADR's own measurement), zstd level 3 with its default
level-3 window (2 MiB) gave 2.9x and with a 16 MiB window 4.3x, in the same time; level 9 with the same window gained
under 1% more.

The owner, on the first draft's six-hour quiet period and hourly pass (PR 210): "I don't like the delay on the
compression. I would like to have the compression but I would like it to be event based not scheduled."

.NET 10's BCL has no zstd (Brotli and gzip/deflate only). The image builds for amd64 and arm64.

## Decision

- **New chunks are zstd, level 3, 16 MiB window** (`ChunkCodec`). Whatever `Content-Encoding` an append arrives with
  (none, `gzip`, or now `zstd`), the registry stores a zstd frame: a zstd body as sent, anything else compressed by the
  registry. Any other `Content-Encoding` is refused with `400` (before, an unknown encoding was stored as if raw). The
  16 MiB bound and `X-Content-SHA256` apply to the uncompressed bytes as before, and a body that expands past 16 MiB
  is refused while it decompresses. The decoder refuses a frame whose window is larger than 16 MiB, so a stored chunk
  never needs more decoding memory than the chunk bound.
- **Each chunk row says how it is stored:** `TranscriptChunks.Encoding`, `gzip` or `zstd`. The migration fills every
  existing row with `gzip` and then drops the column default, so a new row must name its encoding. Old chunks are never
  rewritten on upgrade; every reader (download, redacted read, session history, reprocessing, search indexing) goes
  through one decode switch on the column (`StoredChunkReader`, over `ChunkCodec`). The blob key's extension
  (`.jsonl.gz`, `.jsonl.zst`) is for a person browsing the bucket; nothing reads it.
- **The codec is ZstdSharp.Port** (MIT), a managed port of the reference zstd: no native library to ship per
  architecture. When the BCL gains a zstd stream (planned for .NET 11), `ChunkCodec` is the one place to change, and
  the stored format does not change with it.
- **Compaction stores a transcript's chunks together** (`TranscriptCompactor`, `ChunkCompactionPolicy`). It packs each
  revision's chunks, in offset order, into groups of at most 16 MiB raw and rewrites each group of two or more blobs as
  one zstd blob. The unit is a blob, never a chunk, so a rewrite never leaves part of an old blob in use, and planning
  again after a rewrite finds nothing, so a transcript is rewritten again only for what it gained since.
- **Events start it, never a timer.** `CompactionQueue` is a bounded in-process channel of transcript ids, deduplicated
  (an id already waiting is not added twice; one the worker has taken can be added again at once), and one background
  worker (`CompactionWorker`) drains it, one transcript at a time, never on a request. Three events feed it:
  1. **The session ended.** An append may send `Protostar-Session-Ended: true` (capability `session-ended-signal`); once
     that append has committed, the transcript is queued. A repeated signal, or one for a session with one chunk, costs a
     dequeue and a plan that finds nothing. A session often ends with nothing new to append, because the last turn's
     push already sent it, so `POST /v1/transcripts/{harness}/{key}/ended` (capability `session-ended-endpoint`,
     registry#221) queues the transcript the same way with no chunk.
  2. **Enough loose chunks.** After every append commits, the registry counts the revision's loose zstd chunks (alone in
     their blob, as an append stores them); at 32 chunks or 8 MiB raw (`ChunkCompactionPolicy.IsDue`) the transcript is
     queued. A long session is kept compact before it ends, and a client that never sends the signal is compacted too.
  3. **The registry starts.** The worker queues every transcript with two or more loose zstd chunks in a revision: what
     an in-memory queue lost in a restart, or dropped when it was full (1,024 waiting). It is recovery, not a schedule.
- **A chunk row stays the chunk; only where its bytes live changes.** Search entries cascade from chunk ids, so
  replacing N rows by one would drop them, and positions and hashes are per chunk. A row gains `BlobOffset` (where its
  bytes start in its blob, uncompressed) and `StoredBytes` becomes its share of the blob, in proportion to its length,
  the shares adding up to the blob's size, so summing chunks still sums the store. The unique index on `BlobKey` becomes
  a plain one. Readers keep the last blob they decoded (`StoredChunkReader`), so reading in offset order decodes each
  blob once and memory stays one blob, the same 16 MiB bound as before.
- **Crash safety by order.** The new blob is written first under a fresh key, then the group's rows are pointed at it in
  one transaction that holds them (`FOR UPDATE`) while it checks that every row is still there and still in the blob it
  was read from. Before the commit the old blobs are the truth and the new one is an orphan; after it the new blob is the
  truth. Each group's bytes are checked against every chunk's SHA-256 before they are written.
- **Replaced blobs are deleted right after the commit**, each once no row names it. The orphan sweep stays as the
  backstop: a crash between the commit and the delete, or a delete that fails, leaves an orphan it collects once it is
  older than `ObjectStore:OrphanSweepGrace` (a day).
- **A reader in flight retries once.** A reader holds rows it loaded before it reads their blobs. When a blob cannot be
  read, `StoredChunkReader` reads the chunk's row again; if the chunk has moved it reads it from its new blob, otherwise
  the failure stands. A chunk is moved only by a commit that comes before its old blob is deleted, so the second read
  finds it.
- **Racing writers.** An append only adds rows, so it never conflicts with a compaction; its own event queues the
  transcript again even while the worker is on it, and the next compaction takes the new chunk. Two compactions of the
  same chunks (the worker and `compact-sessions`, or two instances) meet at the held rows: the second finds a row moved,
  saves nothing, deletes its own new blob and queues the transcript again. A session deleted meanwhile is the same: the
  save finds rows gone, and the queued id finds nothing to do.
- **Gzip is the operator's call.** The worker never rewrites a gzip chunk, so an upgrade rewrites no history by itself.
  `compact-sessions` (and `registry.sh compact`, which runs it and then `sweep-orphan-blobs` inside the container)
  compacts every transcript with anything to compact and recompresses gzip chunks, alone or with their neighbours.
- **The saving is visible:** every transcript the API answers carries `storedBytes` (its current revision's chunks in
  the store) beside `length` (raw). Capabilities `zstd-chunk-upload`, `transcript-stored-bytes` and
  `session-ended-signal`. `Compaction:Enabled` (default true) turns the worker off; `compact-sessions` still works.

## Consequences

- Uploads cost more CPU on the registry: a gzip upload is now decompressed (it always was, to hash and parse) and
  compressed again as zstd. zstd level 3 compresses faster than gzip's default levels, so this is small next to the
  network and the database.
- Per chunk, the gain is limited by the chunk: a hook push sends only the turn's new tail, often a few KiB, where no
  codec has much to work with (16 KiB chunks: gzip 1.55x, zstd 1.58x). Most of the saving is compaction's: within
  seconds of a push that says the session ended, and every 32 turns or 8 MiB before that.
- A long session is rewritten as it grows: each compaction packs the loose chunks with the compacted blob before them,
  up to 16 MiB, so its bytes are compressed again roughly every 32 turns. That is zstd level 3 over at most 16 MiB on
  one background worker, and it buys a session that is compact all along instead of only once it ends.
- After every append the registry runs one query over that transcript's chunks for the loose count. It reads index
  pages of one transcript and is small next to the append's own writes.
- The queue is in memory. A restart loses what was waiting, and startup recovery queues it again; a full queue drops an
  event, and the next due append or start queues the transcript. Several instances each run a worker and see only their
  own appends' events; two compacting the same transcript at once are safe (above), only wasteful.
- An append that commits but fails to queue (the process dies at that moment) is caught by startup recovery or by the
  session's next due append. A session with fewer than two loose chunks has nothing to compact.
- A registry rolled back to a release before this one cannot read zstd chunks. Rolling back is restoring the backup
  `registry.sh update` takes first, which holds only gzip chunks, so this is the case only for a rollback that keeps the
  newer data.

## Options considered

- **Keep gzip, at level 9.** 2.2x against 5.0x: the window, not the level, is the limit.
- **Brotli (in the BCL).** It has large windows too and needs no package. Not measured here (no brotli tool on the
  machine); rejected because zstd's speed at level 3 is well established, appends are on the request path, and the
  issue's measurements were zstd's.
- **A native zstd binding.** Faster, but a native library per architecture in the image for a cost that is not the
  bottleneck.
- **Merging rows when compacting.** Fewer rows, but search entries, per-chunk hashes and positions hang off them.
- **A quiet period and an hourly pass** (this ADR's first draft). Simple and cheap, but a session stayed uncompressed for
  six hours after it ended, and a reader in flight could meet a blob the sweep had deleted, which the draft documented
  instead of closing. The owner rejected the delay.
- **Leaving replaced blobs to the orphan sweep.** No delete code, but the space came back a day later, after the sweep's
  grace period; deleting at once with the sweep as backstop costs only the reader retry, which the draft needed anyway.
- **Compacting on the request path.** The session-ended push would wait for a 16 MiB rewrite; the queue keeps appends as
  fast as before.
- **A durable queue (a table of pending transcripts).** Survives restarts without recovery, but adds a write per append;
  the startup query already finds every transcript the queue lost.
- **Compacting gzip history automatically.** An upgrade would then rewrite every stored byte on its own; the owner asked
  that this be the operator's choice.
- **Detecting the codec from the blob's magic bytes instead of a column.** Works for two codecs, but hides a storage
  fact in the bytes, cannot be queried (how much is still gzip?), and makes every reader fetch before it knows how.
