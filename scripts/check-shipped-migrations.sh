#!/usr/bin/env bash
# Refuses a change to an EF Core migration that shipped in a release (CI runs it; registry#148).
#
#   scripts/check-shipped-migrations.sh [<tag>]
#
# Every migration file in the newest release tag (or <tag>) must still be in the working tree, byte for byte as it
# shipped, but for the few edits allowed_edits pins below: a database that ran the shipped migration would never see
# the edit, so any release could no longer upgrade straight to the latest. Files added since the tag pass. The model
# snapshot is not a migration (every new migration rewrites it), so it is not compared. Exits 1 naming each edited,
# deleted or renamed migration.
set -euo pipefail

migrations="src/Protostar.Registry.Api/Infrastructure/Migrations"
snapshot="$migrations/RegistryDbContextModelSnapshot.cs"

cd "$(git rev-parse --show-toplevel)"

# A shallow clone has no tags to compare against, and passing there would hide every edit.
if [ "$(git rev-parse --is-shallow-repository)" = true ]; then
  echo "check-shipped-migrations: this is a shallow clone; fetch full history and tags (actions/checkout fetch-depth: 0)" >&2
  exit 1
fi

# release-please tags releases vN.N.N here (include-component-in-tag is false); protostar-registry-vN.N.N is what it
# would use with the component in the tag. The newest is the highest version of either.
tag="${1:-}"
if [ -z "$tag" ]; then
  tag="$(git tag --list 'v[0-9]*' 'protostar-registry-v[0-9]*' |
    awk '{ version = $0; sub(/^(protostar-registry-)?v/, "", version); print version "\t" $0 }' |
    sort -t "$(printf '\t')" -k1,1V | tail -n 1 | cut -f 2)"
fi
if [ -z "$tag" ]; then
  echo "check-shipped-migrations: no release tag yet, so no migration has shipped; nothing to check"
  exit 0
fi
git rev-parse --verify --quiet "$tag^{commit}" >/dev/null || {
  echo "check-shipped-migrations: no such tag: $tag" >&2
  exit 1
}

# The only edits allowed to a shipped migration, each pinned to the exact file it shipped as and the exact file it may
# become ("path shipped-blob edited-blob"), so any other change to that file still fails. One belongs here only when it
# changes nothing a database that ran the shipped file would have done differently.
#   AccountsWithoutGitHub (registry#327): a ';' closing its UPDATE. The statement is the same, so a database that ran it
#   is as this build would leave it, and EF records a migration by id, not content. Without the ';' the block
#   `migrate --script` wraps the statement in is a syntax error.
allowed_edits="
src/Protostar.Registry.Api/Infrastructure/Migrations/20261221173014_AccountsWithoutGitHub.cs a50e4ac888d05c6232b01c1ea1af6687fd20544f e827dbb4f112779ed065d104ddc6d9c229df9a82
"

failures=0
checked=0
allowed=0
while IFS= read -r file; do
  [ "$file" = "$snapshot" ] && continue
  checked=$((checked + 1))
  if [ ! -f "$file" ]; then
    echo "::error file=$file::$file shipped in $tag and is gone (deleted or renamed)"
    failures=$((failures + 1))
  elif [ "$(git hash-object "$file")" != "$(git rev-parse "$tag:$file")" ]; then
    if printf '%s\n' "$allowed_edits" | grep -qxF "$file $(git rev-parse "$tag:$file") $(git hash-object "$file")"; then
      echo "check-shipped-migrations: $file differs from $tag by an allowed edit (see allowed_edits)"
      allowed=$((allowed + 1))
      continue
    fi
    echo "::error file=$file::$file shipped in $tag and has changed"
    git --no-pager diff --stat "$tag" -- "$file" || true
    failures=$((failures + 1))
  fi
done < <(git ls-tree -r --name-only "$tag" -- "$migrations/")

if [ "$failures" -gt 0 ]; then
  cat >&2 <<EOF

$failures migration file(s) that shipped in $tag differ from the release.
Never edit, squash or remove a migration that has shipped in a release (AGENTS.md, EF Core migrations): databases
that ran it would never see the change, and any release must upgrade straight to the latest. Put the shipped files
back as they were (git checkout $tag -- <file>) and make the change in a new migration
(dotnet ef migrations add <Name>).
EOF
  exit 1
fi

echo "check-shipped-migrations: the $checked migration files shipped in $tag are unchanged, but for $allowed allowed edit(s)"
