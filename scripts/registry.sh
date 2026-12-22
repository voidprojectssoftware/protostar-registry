#!/usr/bin/env bash
# Updates, backs up and rolls back a registry set up by docs/self-hosting/home-server.md. Keep it in that
# folder (~/protostar-registry), next to settings.sh and registry.env.
#
#   ./registry.sh update [TAG]               back up, then run release TAG (default: the newest release)
#   ./registry.sh rollback [BACKUP] [--yes]  put back the database, object store and release of a backup
#                                            taken before an update (default: the newest one)
#   ./registry.sh backup                     write a backup now, with the registry running
#   ./registry.sh compact                    recompress every stored session as zstd and store small chunks
#                                            together, then delete the blobs that replaced (registry#201)
#
# It works only on the containers and volumes settings.sh names (the documented names unless settings.sh
# says otherwise), and refuses to run when they are not what home-server.md starts. It never touches any
# other container or volume. Needs bash, docker and curl.
#
# settings.sh may set, besides REGISTRY_ADDRESS, PORT and TAG (defaults shown):
#   IMAGE=ghcr.io/voidprojectssoftware/protostar-registry
#   NETWORK=protostar
#   POSTGRES_CONTAINER=protostar-postgres         POSTGRES_VOLUME=protostar-postgres
#   OBJECTSTORE_CONTAINER=protostar-objectstore   OBJECTSTORE_VOLUME=protostar-objectstore
#   REGISTRY_CONTAINER=protostar-registry         DATAPROTECTION_VOLUME=protostar-dataprotection
#   BACKUP_DIR=~/protostar-backups
#   HEALTH_TIMEOUT=180                            seconds to wait for a new registry to answer /health
set -euo pipefail

usage="usage: $0 update [TAG] | rollback [BACKUP] [--yes] | backup | compact"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$here"

say() { printf '%s\n' "$*"; }
fail() { printf 'registry.sh: %s\n' "$*" >&2; exit 1; }

[[ -f settings.sh && -f registry.env ]] ||
  fail "run this from the registry folder of docs/self-hosting/home-server.md: $here has no settings.sh and registry.env."
# shellcheck source=/dev/null
. ./settings.sh

: "${PORT:?settings.sh sets no PORT}" "${TAG:?settings.sh sets no TAG}"
IMAGE="${IMAGE:-ghcr.io/voidprojectssoftware/protostar-registry}"
NETWORK="${NETWORK:-protostar}"
POSTGRES_CONTAINER="${POSTGRES_CONTAINER:-protostar-postgres}"
OBJECTSTORE_CONTAINER="${OBJECTSTORE_CONTAINER:-protostar-objectstore}"
REGISTRY_CONTAINER="${REGISTRY_CONTAINER:-protostar-registry}"
POSTGRES_VOLUME="${POSTGRES_VOLUME:-protostar-postgres}"
OBJECTSTORE_VOLUME="${OBJECTSTORE_VOLUME:-protostar-objectstore}"
DATAPROTECTION_VOLUME="${DATAPROTECTION_VOLUME:-protostar-dataprotection}"
BACKUP_DIR="${BACKUP_DIR:-$HOME/protostar-backups}"
HEALTH_TIMEOUT="${HEALTH_TIMEOUT:-180}"
RELEASES_API="https://api.github.com/repos/voidprojectssoftware/protostar-registry/releases/latest"

# registry.env is an env file, not shell (its connection string has semicolons), so read single keys from it.
env_value() { sed -n "s/^$1=//p" registry.env | tail -n 1; }
DB_USER="$(env_value POSTGRES_USER)"
DB_NAME="$(env_value POSTGRES_DB)"
[[ -n "$DB_USER" && -n "$DB_NAME" ]] || fail "registry.env sets no POSTGRES_USER or POSTGRES_DB."

command -v docker >/dev/null || fail "docker is not installed."
command -v curl >/dev/null || fail "curl is not installed."

# --- checks: only ever act on the containers home-server.md starts --------------------------------------

inspect() { docker inspect -f "$2" "$1" 2>/dev/null; }

# require_container <name> <image prefix> <volume or ""> : the container exists, runs that image, mounts that volume.
require_container() {
  local name="$1" image_prefix="$2" volume="$3" image
  image="$(inspect "$name" '{{.Config.Image}}')" || fail "there is no container named $name. Is this the server home-server.md set up?"
  [[ "$image" == "$image_prefix"* ]] ||
    fail "container $name runs $image, not $image_prefix*. It is not the one home-server.md starts; not touching it."
  [[ -z "$(inspect "$name" '{{index .Config.Labels "com.docker.compose.project"}}')" ]] ||
    fail "container $name belongs to a Compose project. Update it with Compose (docs/self-hosting/maintain.md), not this script."
  if [[ -n "$volume" ]]; then
    inspect "$name" '{{range .Mounts}}{{.Name}} {{end}}' | grep -qw -- "$volume" ||
      fail "container $name does not keep its data in volume $volume, as home-server.md has it; not touching it."
  fi
}

check_stack() {
  require_container "$POSTGRES_CONTAINER" "postgres:" "$POSTGRES_VOLUME"
  require_container "$OBJECTSTORE_CONTAINER" "rustfs/rustfs:" "$OBJECTSTORE_VOLUME"
  [[ "$(inspect "$POSTGRES_CONTAINER" '{{.State.Running}}')" == true ]] || fail "$POSTGRES_CONTAINER is not running; start it first."
}

wait_for_postgres() {
  local deadline=$((SECONDS + 60))
  until docker exec "$POSTGRES_CONTAINER" pg_isready -q -h localhost -U "$DB_USER" -d postgres; do
    ((SECONDS < deadline)) || fail "$POSTGRES_CONTAINER did not accept connections within 60 seconds."
    sleep 1
  done
}

# --- backup ------------------------------------------------------------------------------------------------

# write_backup <dir>: the database dump, the object store's files and the registry folder, as back-up-and-restore.md
# describes, plus the release it was taken on (rollback starts that release again). A subshell, so its umask
# keeps the backup readable by you alone.
write_backup() (
  local dir="$1"
  umask 077
  mkdir -p "$dir"
  say "Backing up to $dir"
  say "  database: pg_dump of $DB_NAME"
  docker exec "$POSTGRES_CONTAINER" pg_dump -U "$DB_USER" -Fc "$DB_NAME" > "$dir/registry.dump.partial"
  mv "$dir/registry.dump.partial" "$dir/registry.dump"
  say "  object store: $OBJECTSTORE_VOLUME (stopped for the copy, so it is consistent)"
  docker stop "$OBJECTSTORE_CONTAINER" >/dev/null
  if ! docker run --rm -v "$OBJECTSTORE_VOLUME:/data:ro" -v "$dir:/backup" -e OWNER="$(id -u):$(id -g)" alpine \
      sh -c 'umask 077 && tar czf /backup/objectstore.tgz -C /data . && chown "$OWNER" /backup/objectstore.tgz'; then
    docker start "$OBJECTSTORE_CONTAINER" >/dev/null
    fail "copying the object store failed; it is running again. The backup in $dir is incomplete."
  fi
  docker start "$OBJECTSTORE_CONTAINER" >/dev/null
  say "  registry folder: $here (token keys, TLS certificate, registry.env)"
  cp -a "$here" "$dir/registry-folder"
  printf '%s\n' "$TAG" > "$dir/tag"
  say "  release: $TAG"
)

# --- the registry container -------------------------------------------------------------------------------

# start_registry <tag>: the registry command of home-server.md step 6.
start_registry() {
  docker run -d --name "$REGISTRY_CONTAINER" --network "$NETWORK" --restart unless-stopped \
    -p "$PORT:8443" \
    --env-file registry.env \
    --env-file token-certs/passwords.env \
    -v "$here/tls/tls.pfx:/tls/tls.pfx:ro" \
    -v "$here/token-certs:/token-certs:ro" \
    -v "$DATAPROTECTION_VOLUME:/home/app/.aspnet/DataProtection-Keys" \
    "$IMAGE:$1" >/dev/null
}

remove_registry() {
  if inspect "$REGISTRY_CONTAINER" '{{.Id}}' >/dev/null; then
    require_container "$REGISTRY_CONTAINER" "$IMAGE:" ""
    docker rm -f "$REGISTRY_CONTAINER" >/dev/null
  fi
}

# wait_healthy <tag>: /health answers Healthy and /v1/meta names the tag's version; prints why not and returns 1.
wait_healthy() {
  local want="${1#v}" deadline=$((SECONDS + HEALTH_TIMEOUT)) meta version
  say "Waiting for https://localhost:$PORT/health (up to $HEALTH_TIMEOUT seconds)"
  until curl -sk --max-time 5 "https://localhost:$PORT/health" 2>/dev/null | grep -q Healthy; do
    if ((SECONDS >= deadline)); then
      say "The registry did not answer Healthy within $HEALTH_TIMEOUT seconds. Its last log lines:"
      docker logs --tail 20 "$REGISTRY_CONTAINER" 2>&1 | sed 's/^/  | /'
      return 1
    fi
    if [[ "$(inspect "$REGISTRY_CONTAINER" '{{.RestartCount}}')" -ge 3 ]]; then
      say "The registry keeps exiting (restarted $(inspect "$REGISTRY_CONTAINER" '{{.RestartCount}}') times). Its last log lines:"
      docker logs --tail 20 "$REGISTRY_CONTAINER" 2>&1 | sed 's/^/  | /'
      return 1
    fi
    sleep 2
  done
  meta="$(curl -sk --max-time 5 "https://localhost:$PORT/v1/meta")"
  version="$(printf '%s' "$meta" | sed -n 's/.*"version": *"\([^"]*\)".*/\1/p')"
  if [[ "$version" != "$want" ]]; then
    say "The registry is healthy but /v1/meta says version '$version', not $want: $meta"
    return 1
  fi
  say "Healthy, and /v1/meta says version $version."
}

# set_tag <tag>: rewrites the TAG line of settings.sh, keeping its comment.
set_tag() {
  sed -i.bak -E "s/^TAG=[^[:space:]#]*/TAG=$1/" settings.sh && rm -f settings.sh.bak
  grep -q "^TAG=$1\([[:space:]#]\|$\)" settings.sh || fail "could not write TAG=$1 into settings.sh; set it by hand."
  say "settings.sh now names $1."
}

# --- commands ----------------------------------------------------------------------------------------------

newest_release() {
  curl -fsSL --max-time 20 -H "Accept: application/vnd.github+json" "$RELEASES_API" |
    sed -n 's/.*"tag_name": *"\([^"]*\)".*/\1/p' | head -n 1
}

cmd_update() {
  local to="${1:-}" from="$TAG" backup
  check_stack
  require_container "$REGISTRY_CONTAINER" "$IMAGE:" ""
  local running
  running="$(inspect "$REGISTRY_CONTAINER" '{{.Config.Image}}')"
  [[ "$running" == "$IMAGE:$from" ]] ||
    fail "settings.sh names $from but $REGISTRY_CONTAINER runs $running. Make them agree before updating."

  if [[ -z "$to" ]]; then
    to="$(newest_release)" || true
    [[ -n "$to" ]] || fail "could not read the newest release from GitHub; name one: $0 update vX.Y.Z"
  fi
  [[ "$to" =~ ^[A-Za-z0-9_.-]+$ ]] || fail "'$to' is not an image tag."
  if [[ "$to" == "$from" ]]; then
    say "The registry already runs $from. Nothing to do."
    return 0
  fi

  say "Updating the registry from $from to $to."
  say "Release notes: https://github.com/voidprojectssoftware/protostar-registry/releases/tag/$to"

  # Pull first: a tag that does not exist fails here, before anything stops.
  say "Pulling $IMAGE:$to"
  if ! docker pull -q "$IMAGE:$to" >/dev/null; then
    docker image inspect "$IMAGE:$to" >/dev/null 2>&1 ||
      fail "could not pull $IMAGE:$to. Nothing changed: the registry still runs $from."
    say "  could not pull it; using the copy already on this machine."
  fi

  # Stop the registry for the backup, so nothing is written between the database dump and the object store copy.
  say "Stopping the registry for the backup"
  docker stop "$REGISTRY_CONTAINER" >/dev/null
  backup="$BACKUP_DIR/$(date +%Y-%m-%d-%H%M%S)-before-$to"
  # Any failure while backing up starts the old registry again before the script exits.
  trap 'docker start "$REGISTRY_CONTAINER" >/dev/null; say "The backup failed, so the update stopped. The registry runs $from again." >&2' EXIT
  write_backup "$backup"
  trap - EXIT

  local rollback="cd $here && ./registry.sh rollback $backup"
  say "Starting $to"
  docker rm -f "$REGISTRY_CONTAINER" >/dev/null
  if ! start_registry "$to" || ! wait_healthy "$to"; then
    say ""
    say "The update to $to failed. settings.sh still names $from. To put back the registry and its data as they were"
    say "before the update, run:"
    say ""
    say "  $rollback"
    exit 1
  fi

  set_tag "$to"
  say ""
  say "Updated from $from to $to. Everyone stays signed in."
  say "The backup taken first is $backup. If $to misbehaves, go back with:"
  say "  $rollback"
}

# Runs compaction over every session, gzip chunks an earlier registry stored included, which the registry never rewrites by
# itself (ADR 0014). It deletes each blob it replaced as it goes; the orphan sweep after it collects any a failed delete
# left, once they are older than its grace period (a day by default). Both run inside the registry
# container, with its own configuration, while it keeps serving. Take a backup first if you want one.
cmd_compact() {
  check_stack
  require_container "$REGISTRY_CONTAINER" "$IMAGE:" ""
  [[ "$(inspect "$REGISTRY_CONTAINER" '{{.State.Running}}')" == true ]] || fail "$REGISTRY_CONTAINER is not running; start it first."
  say "Compacting every stored session (this reads and rewrites the whole object store; it can take a while)"
  docker exec "$REGISTRY_CONTAINER" dotnet Protostar.Registry.Api.dll compact-sessions ||
    fail "compaction did not finish; what it did is kept, and running it again carries on."
  say "Sweeping blobs no chunk uses"
  docker exec "$REGISTRY_CONTAINER" dotnet Protostar.Registry.Api.dll sweep-orphan-blobs
}

cmd_backup() {
  check_stack
  write_backup "$BACKUP_DIR/$(date +%Y-%m-%d-%H%M%S)"
  say "Done. Keep a copy somewhere other than this disk, and keep it private."
}

cmd_rollback() {
  local backup="" yes=""
  for arg in "$@"; do
    case "$arg" in
      --yes) yes=1 ;;
      -*) fail "unknown option $arg; $usage" ;;
      *) [[ -z "$backup" ]] || fail "$usage"; backup="$arg" ;;
    esac
  done
  if [[ -z "$backup" ]]; then
    # A rollback's own safety copy (*-before-rollback-*) is never the default: rolling back twice would undo the first.
    backup="$(find "$BACKUP_DIR" -mindepth 1 -maxdepth 1 -type d -name '*-before-*' ! -name '*-before-rollback-*' 2>/dev/null |
      sort | tail -n 1)"
    [[ -n "$backup" ]] || fail "there is no backup taken before an update in $BACKUP_DIR; name one: $0 rollback <folder>"
  fi
  backup="${backup%/}"
  [[ -f "$backup/registry.dump" && -f "$backup/objectstore.tgz" && -f "$backup/tag" ]] ||
    fail "$backup is not a complete backup (it needs registry.dump, objectstore.tgz and tag)."
  local to
  to="$(cat "$backup/tag")"
  [[ "$to" =~ ^[A-Za-z0-9_.-]+$ ]] || fail "$backup/tag does not hold an image tag."

  check_stack
  say "Rolling back to $backup:"
  say "  the registry goes back to $to, and the database and object store to what they held at that backup."
  say "  Anything stored since then is lost."
  if [[ -z "$yes" ]]; then
    [[ -t 0 ]] || fail "rollback replaces the registry's data; run it in a terminal, or add --yes."
    local answer
    read -rp "Type yes to go on: " answer
    [[ "$answer" == yes ]] || fail "stopped; nothing changed."
  fi

  docker image inspect "$IMAGE:$to" >/dev/null 2>&1 || docker pull -q "$IMAGE:$to" >/dev/null ||
    fail "could not pull $IMAGE:$to. Nothing changed."

  # Read both files through before anything is removed. pg_restore --list reads only the table of contents at the
  # start of the dump, so a dump cut off after it can still pass; converting the whole archive to SQL reads every
  # data block.
  say "Checking the backup can be read"
  docker exec -i "$POSTGRES_CONTAINER" pg_restore -f - < "$backup/registry.dump" >/dev/null 2>&1 ||
    fail "$backup/registry.dump cannot be read by pg_restore (damaged or not a pg_dump -Fc file). Nothing changed."
  docker run --rm -v "$backup:/backup:ro" alpine tar -tzf /backup/objectstore.tgz >/dev/null 2>&1 ||
    fail "$backup/objectstore.tgz cannot be read by tar (damaged or incomplete). Nothing changed."

  # Keep what is here now, so this rollback can itself be undone. The registry is stopped first, as for an update.
  local before_rollback
  before_rollback="$BACKUP_DIR/$(date +%Y-%m-%d-%H%M%S)-before-rollback-from-$TAG"
  if inspect "$REGISTRY_CONTAINER" '{{.Id}}' >/dev/null; then
    require_container "$REGISTRY_CONTAINER" "$IMAGE:" ""
    docker stop "$REGISTRY_CONTAINER" >/dev/null
  fi
  trap 'docker start "$REGISTRY_CONTAINER" >/dev/null 2>&1; say "The backup of the current state failed, so the rollback stopped. Nothing changed." >&2' EXIT
  write_backup "$before_rollback"
  trap - EXIT
  say "The state before this rollback is saved in $before_rollback; to undo the rollback:"
  say "  ./registry.sh rollback $before_rollback"

  # From here on the current data is being replaced; any failure says where the copy of it is.
  trap 'say "The rollback failed part way. The registry'"'"'s state before it is in $before_rollback; put it back with:" >&2
        say "  ./registry.sh rollback $before_rollback --yes" >&2' EXIT

  say "Removing the registry container"
  remove_registry

  # Drop and create rather than pg_restore --clean: --clean drops only what the dump has, so tables a newer
  # release added would stay behind and break the next update to it.
  say "Restoring the database from $backup/registry.dump"
  wait_for_postgres
  docker exec "$POSTGRES_CONTAINER" psql -q -v ON_ERROR_STOP=1 -U "$DB_USER" -d postgres \
    -c "DROP DATABASE IF EXISTS \"$DB_NAME\" WITH (FORCE)" -c "CREATE DATABASE \"$DB_NAME\"" >/dev/null
  docker exec -i "$POSTGRES_CONTAINER" pg_restore -U "$DB_USER" -d "$DB_NAME" --no-owner --exit-on-error \
    < "$backup/registry.dump"

  # Sessions deleted after the backup had their chunks removed from the object store, so the database alone
  # would point at missing files. Restoring both puts the registry exactly where the backup was.
  say "Restoring the object store from $backup/objectstore.tgz"
  docker stop "$OBJECTSTORE_CONTAINER" >/dev/null
  docker run --rm -v "$OBJECTSTORE_VOLUME:/data" -v "$backup:/backup:ro" alpine \
    sh -c 'find /data -mindepth 1 -delete && tar xzf /backup/objectstore.tgz -C /data'
  docker start "$OBJECTSTORE_CONTAINER" >/dev/null

  say "Starting $to"
  start_registry "$to"
  wait_healthy "$to" ||
    fail "the restored registry did not come up. The data is restored; see docker logs $REGISTRY_CONTAINER."
  set_tag "$to"
  trap - EXIT
  say ""
  say "Rolled back to $to with the data of $backup."
  say "To undo it: ./registry.sh rollback $before_rollback"
}

case "${1:-}" in
  update) shift; [[ $# -le 1 ]] || fail "$usage"; cmd_update "$@" ;;
  rollback) shift; cmd_rollback "$@" ;;
  backup) shift; [[ $# -eq 0 ]] || fail "$usage"; cmd_backup ;;
  compact) shift; [[ $# -eq 0 ]] || fail "$usage"; cmd_compact ;;
  -h|--help|help) say "$usage" ;;
  *) fail "$usage" ;;
esac
