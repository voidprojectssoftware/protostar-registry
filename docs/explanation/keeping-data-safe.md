---
sidebar_position: 4
title: How it keeps data safe through upgrades and cleaning
---

# How it keeps data safe through upgrades and cleaning

A registry migrates its own database, deletes content nobody uses and rewrites what it stored. Each of those could destroy data if it
ran against the wrong thing. This page is about how they are kept from doing so, and what that asks of you.

## It migrates itself when it starts

Every release brings its database up to date as it starts, before it answers anything or begins its background work. There is no separate step
to forget. If several copies start together, one migrates while the others wait for it, then find nothing left to do. They wait on a lock
in the database that ends with the copy holding it, so a copy that dies part way does not keep the rest waiting. A migration that fails
stops the registry, and nothing is served from a half-made schema.

Migrations that were released are never changed, so any release can go straight to the newest.

They only go forward. If you start an older release on a database that a newer one migrated, it meets migrations it does not know. It names them and exits without changing anything, because it
cannot tell whether it would damage tables it does not understand. This is why going back means putting back a backup, and why every
upgrade begins with one.

Some people want the change made separately, by a pipeline or by someone who reads the SQL first. For them the registry can be told to check
only, and the image can migrate on its own: [How to migrate the database as its own step](../self-hosting/operations/migrate-separately.md).

In a rolling deploy, the old release is still serving when the new one migrates. It keeps serving, but its cleaning and compaction look at
the migrations again before they delete anything, and stop.

## Why a store belongs to one database

Content can be left behind: an upload that broke off, a session deleted while the store was not answering. A sweep deletes whatever the
database does not refer to, once it is older than a day. The wait is there so that it does not take a chunk whose record is still being written.

That is safe only when the database and the store belong together. A connection string that names an empty database, beside a real store,
makes everything in the store look unused. So the registry keeps a random id in the store, in a file named `.protostar-store-id`, and the same
id in the database. It starts only when they agree.

A registry takes a store without being asked in two cases. One is a new registry: no sessions, and nothing in the store. The other is a registry from before
the marker existed, whose store holds more than half of a sample of up to ten pieces that the database refers to. Everything else is for a person to decide, with a
[command](../self-hosting/operations/object-store.md#take-a-folder-or-bucket-on-purpose). It is a command and not a setting so that nobody can leave it on and have it
approve the next mistake. The full reasoning is in [ADR 0016](../architecture/decisions/0016-an-object-store-belongs-to-one-database.md).

There is a second guard inside the sweep. When the database refers to no session content at all and the store holds some, the sweep deletes nothing and
logs a warning on each pass. The price is small: a registry whose last session was deleted keeps its leftovers until it stores a session again.

One more consequence: the registry needs its store in order to start.

## Why small pieces are joined

A session arrives turn by turn, each turn as a small piece. Small pieces compress badly. So the registry joins them, up to 16 MiB at a time, and deletes
the pieces it replaced. One real session of 10 MB, sent turn by turn, took about 6.8 MB before and 2.3 MB after.

Events start this, not a clock: a session that ends, 32 loose pieces or 8 MiB of them, and the registry's own start, which picks up what a restart
interrupted. The offsets and hashes of the pieces do not change, so a joined session is the same session.

Releases before zstd stored gzip. The registry does not rewrite those by itself, since that means reading the whole store.
[It does when you ask](../self-hosting/operations/reclaim-space.md). [ADR 0014](../architecture/decisions/0014-transcript-chunks-are-stored-as-zstd.md) has the measurements.

## Why sessions are read again

A release can learn to read sessions better: a new kind of message, a new pattern for a secret. The registry still has the originals, so
it reads them again and improves the lists and the index. Nobody uploads anything and no CLI is upgraded. It looks for such work at start and each hour.
A pass with nothing to do is a few small queries, and one with a lot to do pauses between batches so that it does not hold the database.

## Why a backup has two halves

Stored content is never changed, only added and deleted. If only the database is put back, it refers to content that was deleted since, and those sessions are broken.
If only the store is put back, sessions sent since are missing. The database and the store from the same backup are the one combination that is exactly what
the registry was.

When both cannot be copied at one moment, copy the database first. Everything it refers to is then already in the store. What arrived in between is
only unused content, which the sweep removes.

## Why the token keys are files

The registry signs its tokens with one key and encrypts others with a second. Every CLI keeps its tokens through restarts and upgrades, so the keys
have to outlive the container. A file beside the deployment is backed up with it. An environment variable is seen by anybody who can inspect
the container, and tends to end up in logs and shell histories. Its password alone, in the environment, is worth little without the file.

A host with no disk is the exception. There the file's bytes can be given in base64, from a secret store.

The certificates are self-signed, and that is right. Only the key pair is used; the public half is published for whoever checks a token, and no
one follows a chain. Without its certificates a registry stops rather than use its development keys, which would sign everyone out at the next start.

The keys cannot yet be replaced without signing everybody out. A certificate lasts ten years and is refused after that, so replacing them once in that time has to be planned.
