---
sidebar_position: 6
title: How to reclaim space from old sessions
sidebar_label: Reclaim space
---

# How to reclaim space from old sessions

Sessions stored by a release from before zstd compression take more room than they need. The registry leaves them as they are until you ask:

```bash
cd ~/protostar-registry && ./registry.sh compact
```

Without the script:

```bash
docker exec protostar-registry dotnet Protostar.Registry.Api.dll compact-sessions
docker exec protostar-registry dotnet Protostar.Registry.Api.dll sweep-orphan-blobs
```

The registry keeps serving. Each session is read back, checked against the hashes it was uploaded with, and written again in larger pieces. It needs
room for one extra piece of up to 16 MiB. It reads the whole store, so it can take a while. If it stops part way, run it again and it carries on.

To see the result, `protostar sessions show <id>` gives a session's size and what is stored for it.

Newer sessions are compacted as they arrive. [Why small pieces are joined](../../explanation/keeping-data-safe.md#why-small-pieces-are-joined) says how much it saves.
