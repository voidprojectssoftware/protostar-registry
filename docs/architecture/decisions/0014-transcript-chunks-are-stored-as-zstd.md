# 0014. Transcript chunks are stored as zstd, and each chunk says how it is stored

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
  through one decode switch on the column (`TranscriptService.ReadStoredChunkAsync`). The blob key's extension
  (`.jsonl.gz`, `.jsonl.zst`) is for a person browsing the bucket; nothing reads it.
- **The codec is ZstdSharp.Port** (MIT), a managed port of the reference zstd: no native library to ship per
  architecture. When the BCL gains a zstd stream (planned for .NET 11), `ChunkCodec` is the one place to change, and
  the stored format does not change with it.
- **The saving is visible:** every transcript the API answers carries `storedBytes` (its current revision's chunks in
  the store) beside `length` (raw). Capabilities `zstd-chunk-upload` and `transcript-stored-bytes`.

## Consequences

- Uploads cost more CPU on the registry: a gzip upload is now decompressed (it always was, to hash and parse) and
  compressed again as zstd. zstd level 3 compresses faster than gzip's default levels, so this is small next to the
  network and the database.
- Per chunk, the gain is limited by the chunk: a hook push sends only the turn's new tail, often a few KiB, where no
  codec has much to work with (16 KiB chunks: gzip 1.55x, zstd 1.58x). Most of the saving needs small chunks combined
  into larger blobs, which is compaction (registry#201, part two).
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
- **Detecting the codec from the blob's magic bytes instead of a column.** Works for two codecs, but hides a storage
  fact in the bytes, cannot be queried (how much is still gzip?), and makes every reader fetch before it knows how.
