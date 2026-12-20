# 0013. Blob storage is a provider: S3-compatible is the main adapter, a folder is the other

- **Status:** Accepted 2026-12-14
- **Date:** 2026-12-14
- **Issue:** registry#202. Amends ADR 0001 (which rejected the API's local disk) and ADR 0011 (the object store spans).

## Context

The owner, 2026-12-14:

> "We should also consider storage a provider pattern where there are many things we can plug in under the hood, s3
> being one of them."

`IBlobStore` (`Infrastructure/BlobStorage.cs`) was already the port: put, copy-to, list a page, delete. It had one
adapter, `S3BlobStore`, always wrapped by `TracedBlobStore` (ADR 0011). A small self-hosted registry therefore needed
three containers (the registry, Postgres and RustFS) and a second set of credentials, even for one person on one
machine. ADR 0001 rejected the API's local disk as the only store, because it ties content to one host; that is still
true, and is exactly what a one-host registry accepts.

## Decision

**`ObjectStore:Provider` picks the adapter:** `s3` (the default, today's behaviour) or `filesystem`. Only the named one
is built (`ObjectStoreRegistration.AddObjectStore`), so a filesystem registry needs no S3 settings; the S3 credentials
are required only for `s3`, and `ObjectStore:Root` only for `filesystem`. An unknown value refuses to start.

**Every adapter sits behind `TracedBlobStore`,** and neither adapter is a service of its own, so nothing can reach one
without a span. S3 keeps its spans exactly as ADR 0011 names them (`S3.PutObject` and so on, Client, with the S3
conventions). The filesystem makes no remote call, so its spans are Internal, `FileSystem.Put`, `FileSystem.CopyTo`,
`FileSystem.ListPage` and `FileSystem.Delete`, with the key as `protostar.blob.key` and never the folder's path.
`TelemetryArchitectureTests` refuses code other than `TracedBlobStore` and the registration that reaches either adapter,
and fails when a third `IBlobStore` appears, so a new adapter is a deliberate change to that test.

**What an adapter must guarantee** (the contract suite, `test/Protostar.Registry.Acceptance/ObjectStore/`, runs every
claim against each adapter in CI: S3 over RustFS 1.0.5, filesystem over a temporary folder):

- A put replaces what was at the key, and a reader sees the old content or the new, never part of either.
- A key read back gives the bytes that were put; reading a missing key fails.
- A listing returns the keys under a prefix in ordinal key order, a page at a time (at most 1,000 keys a page), with
  the whole key, `/` included. Its continuation token is opaque to callers.
- A put while a listing is in progress never makes the listing skip or repeat a key that was there when it started,
  and the listing stays in key order. The orphan sweep (`OrphanChunkBlobSweep`) relies on this.
- Each listed blob has a `LastModified`, by the store's clock, which the sweep's grace period is measured against.
- Deleting a missing key succeeds, so overlapping sweeps on several instances are safe.

**Keys** are made of ids: `/`-separated segments of ASCII letters, digits, `-`, `_` and `.`, none empty and none starting
with `.`, and no key is a folder of another key (`a/b` and `a/b/c` cannot both exist). Every key the registry makes
(`transcripts/{owner}/{transcript}/r{revision}/{offset}-{guid}.jsonl.gz`) is of that form. S3 would accept more; the
filesystem adapter refuses anything else with an `ArgumentException`, which is how `..`, rooted paths, backslashes,
drive letters and names Windows cannot hold never reach the disk.

**How the filesystem adapter meets the contract:**

- A blob is a file under `ObjectStore:Root`, its key's segments as folders.
- A put writes a hidden temporary file (`.{name}.{guid}.tmp`) beside the blob, flushes it to disk, and renames it over
  the blob. Listing skips hidden names, so a temporary file is never listed, including one a crash left behind.
- A listing walks the folders in key order: a folder sorts as its name plus `/`, which is how every key inside it
  starts, so sorting each folder's entries that way orders the whole tree as its keys sort. The continuation token is
  the page's last key; the next page starts after it, and subtrees wholly before it are not read.
- **`LastModified` is the file's last write time.** The rename keeps the temporary file's time, which is when the put
  wrote the bytes. It is the API host's clock, the same host that judges the grace period, so there is no skew between
  them; copying blobs with a tool that does not keep modification times makes every copied blob look new, which only
  delays the sweep by one grace period.
- A delete removes the folders it emptied, up to the root, so deleted sessions leave no tree of empty folders. A put
  that loses its folder to such a delete in the moment between creating it and opening the temporary file creates it
  again.

**Why one S3-compatible adapter rather than one adapter per cloud:** AWS S3, Cloudflare R2, Backblaze B2, Wasabi,
RustFS, MinIO, Garage, SeaweedFS and Google Cloud Storage (through its XML API's S3 interoperability) all speak the S3
API the registry uses, with path-style addressing and checksums only where required. One adapter tested against one of
them covers them all, and each further adapter is a second set of SDK behaviour, retries and failure types to trace and
test. Native Azure Blob and GCS adapters are written only when someone cannot use the S3 adapter.

## Consequences

- A self-hosted registry can run as two containers, the registry and Postgres, with a volume for blobs. The registry
  container must be able to write to that folder (the image runs as UID 1654).
- The filesystem provider is for one API host, or several hosts that share one volume. It gives none of what an
  object store does beyond that: no replication, versioning or lifecycle rules. Backing it up means backing up the
  folder.
- Moving between providers is copying: the keys are the same, so the operator copies the bucket's objects into the
  folder (or the folder's files into the bucket) with the key as the relative path, and changes `ObjectStore:Provider`.
  `docs/self-hosting/maintain.md` shows how.
- Durability of the rename itself depends on the filesystem: the file's bytes are flushed before the rename, the folder
  entry is not. A power cut just after a put can lose that put on some filesystems; the database row written after it
  then names a missing blob and reading that chunk fails. Accepted for the small registries this is for.
- *Update (registry#211, 2026-12-14):* an unmounted volume leaves `ObjectStore:Root` an empty folder on the container's
  disk, where new blobs vanish with the container and old ones cannot be read. The folder now holds a hidden marker,
  `.protostar-store-id`, with a random id that the database also records (table `ObjectStoreFolders`, one row). At
  start (and before `sweep-orphan-blobs` and `reparse-sessions`), the registry starts only when the marker holds the
  recorded id. The one exception is a new install: no recorded id, no blobs in the folder and no chunk rows, which gets
  the marker. Once an id is recorded, an empty folder without the marker is refused even with no sessions yet, since that
  is an unmounted volume. The marker is written by the start check (`ObjectStoreFolderCheck`), not by the adapter's first
  put as the issue sketched, so `FileSystemBlobStore` stays a plain `IBlobStore` with no database behind it. Taking a
  folder on deliberately (blobs copied in from a bucket or a backup) is the operator command `adopt-object-store-folder`,
  not a setting, so it cannot be left on to wave through the next unmounted volume. Nothing changes for `s3`.
- *Update (registry#274, 2026-12-20):* buckets have the same marker and the same check, now `ObjectStoreOwnership`, and the
  command is `adopt-object-store` for both providers ([ADR 0016](./0016-an-object-store-belongs-to-one-database.md)). The
  adapters read and write the marker.
- *Update (registry#207, 2026-12-14):* besides the contract suite, the acceptance features that touch blobs (tagged
  `@object-store`: reading and deleting sessions, the orphan sweep, reprocessing) also run in CI with the whole registry
  on the filesystem provider (`PROTOSTAR_ACCEPTANCE_OBJECT_STORE=filesystem`, job `filesystem-features`), and the
  filesystem contract class runs on Windows (`filesystem-contract-windows`). Both are jobs beside `build-test`, not
  steps in it, so they add no wall time.
- The filesystem adapter's failures are .NET I/O exceptions (`FileNotFoundException` for a missing blob), where S3's
  are AWS SDK ones. No caller branches on either.

## Options considered

- **Keep S3 only, and tell small registries to run RustFS.** Rejected by the owner's request: a second container and a
  second set of credentials for one person's registry is real friction, and RustFS on the same host gives nothing a
  folder does not.
- **One adapter per cloud (native Azure Blob, native GCS).** Deferred, see above.
- **The filesystem adapter listing by sorting every key under the prefix.** Simpler, but every page would read the whole
  tree. The walk reads only what the page needs.
