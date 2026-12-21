# 0016. An object store belongs to one database, and a marker in it says which

- **Status:** Accepted 2026-12-20
- **Date:** 2026-12-20
- **Issue:** registry#274. Extends ADR 0013's folder marker (registry#211) to buckets. Related: registry#271, registry#273.

## Context

The orphan sweep deletes every blob its database does not reference. Pointed at the wrong bucket, or at the wrong
database, a registry therefore deletes another registry's sessions, one grace period old or more. Since registry#271 a sweep
stops when its database references nothing at all, but one pushed session ends that protection, and CLI hooks push on their own.

The `filesystem` provider already refuses a folder that is not its own: a marker file in the folder and the same id in the
database. Buckets had nothing, and there are buckets in use that have no marker.

## Decision

**Both providers follow one rule (`ObjectStoreOwnership`).** The store holds a marker, `.protostar-store-id` at its root, with
a random id. The database records the same id (the one row of `ObjectStoreFolders`, which now also says which provider it is
about and whether the marker was seen). The registry runs only when they agree. This is checked before serving and before
every command that uses the store, whatever `Database:Migrate` says: `off` skips schema checks only. With `Startup:Checks=first-use`
(ADR 0017, section 8) it is checked before the first use of the database or the store instead, and a refusal answers `503`.

| The database recorded | The store's marker | Content | Result |
|---|---|---|---|
| an id | the same id | any | starts |
| any | a different id, or one the database did not record | any | refused, see the exception below |
| an id it has seen in a store of this kind | none | any | refused: emptied, unmounted or the wrong one |
| nothing | none | neither holds any | a new install: takes the store |
| nothing | none | the store holds **more than half** of the blobs checked | an install from before markers: takes the store |
| nothing | none | anything else | refused |

"Nothing" includes a row about the other provider (a registry that moved from a folder to a bucket) and a first start that
died before it wrote the marker. The exception: an empty folder that kept a marker, beside an empty database, is taken, as
before. An empty bucket with a marker is not, because it may be another new registry's.

**What counts as clearly belonging together.** Up to 10 of the blob keys the database references, spread over the whole
history by hash, are looked up in the bucket, one `ListObjectsV2` each. A key ends in a random id, so a single match already
proves that the bucket held this database's content. More than half is asked for because a match does not prove the bucket
*still* holds it: a few lost blobs must not stop a healthy registry, and a bucket that lost most of them is something an
operator should look at before a sweep runs.

**What that does in each case:**

- *Database restored from an older backup, bucket kept.* A backup from after the marker starts. One from before it is
  refused, since the marker is an id the database does not know, and the operator adopts. A staging database restored from a
  production dump and pointed at production's bucket looks exactly the same, which is why content is not enough here.
- *Bucket restored without its marker.* Refused; the operator adopts. Restored with its marker: starts.
- *Empty database, full bucket,* or *full database, empty bucket.* Refused.
- *A database whose last session was deleted just before the upgrade, with blobs left in the bucket.* Refused too: it cannot
  be told apart from an empty database. The operator adopts.
- *Two registries sharing one bucket.* The first to start takes it, the second is refused. When both start in the same
  moment, each reads the marker back after writing it. The one that was overwritten is refused then or at its next start, and
  deletes nothing meanwhile.

**Taking a store is three steps that can each be repeated:** record the id, write the marker, record that the marker is
there. A start that dies in between is finished by the next. Instances of one registry starting together meet at the
database's single row, so they all write the same id. A refusal is decided twice before it stands, so an instance that read
halfway through another's first start does not give up.

**The marker is not a blob.** `IBlobStore` reads and writes it through its own two methods. No listing returns it, and put, get
and delete refuse its name as a key. The sweep lists `transcripts/` only, which it is not under. Clients never name keys.

**Deleting asks again.** `BlobDeletionGuard` reads the marker on every page of a sweep and before each transcript is
compacted, so a registry that is still serving when its bucket is adopted for another database stops deleting.
`sweep-orphan-blobs` never takes a store: it runs on a recognised one or exits 1.

**The operator's way past a refusal is the command `adopt-object-store`.** It writes a new id in both places and says what it
found. `adopt-object-store-folder` still works, for folders.

**On AWS Lambda the first cold start takes the bucket, not `migrate`.** Where migrating is its own step, that step often has
only the connection string (the Kubernetes Job in `production.md` does), so `migrate` cannot require a store; and it runs while
the old version still serves. The first start costs at most 13 small S3 calls (one write), once in the bucket's life. Every
later start costs one `GetObject` of 37 bytes and no write. It needs `GetObject`, `PutObject` and `ListBucket`, which the role has.

## Consequences

- **The registry no longer starts without its object store.** It cannot tell whose the store is. It waits up to 30 seconds
  for one that does not answer, because RustFS answers its health check before it serves S3, then exits 1 and the container
  restarts. With `ObjectStore:CreateBucket=false` a bucket that does not exist refuses to start, where before every upload failed.
- **A copy is recognised.** Copying a bucket copies its marker, and a restored dump holds the id, so a second environment made
  from both starts at once, and would also start on the *original* bucket if pointed at it. Run `adopt-object-store` in the
  second environment before it serves: its id is then its own, and each refuses the other's bucket. Nothing can detect this:
  a moved bucket looks the same.
- **Bucket versioning** keeps old markers as noncurrent versions, which the registry never reads. Restoring an older version of the
  marker undoes an adoption. A lifecycle rule that expires *current* objects would remove the marker, and the sessions with it.
- Two registries that already share one bucket and one of which takes it: its sweep deletes the other's blobs, as it does
  today. The marker stops this for the second registry's starts, it does not divide a shared bucket.
- An older release ignores the marker. Going back to one means restoring the database from before this migration; if the
  bucket is not restored with it, the next upgrade finds a marker the database does not know and asks the operator to adopt.
  `registry.sh rollback` restores both, so it needs no step.
- A registry that moves its content from a folder to a bucket, or back, is recognised by that content or by a marker copied
  along. A folder or bucket that still has an older marker is refused until the operator adopts it.

## Options considered

- **Only the operator adopts existing buckets.** Safest, and every existing registry would stop on upgrade.
- **Adopt whenever any blob matches.** Accepts a bucket that lost most of its content.
- **The bucket's name in the database instead of a marker.** Cannot see a bucket emptied, replaced or shared.
- **Tags or bucket metadata.** Need bucket-level permissions the role does not have.
- **A conditional write (`If-None-Match`) for the marker.** Closes the same-moment race on stores that support it, and fails
  on S3-compatible stores that do not. Reading back works on all of them.
