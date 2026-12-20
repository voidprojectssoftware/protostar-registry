#!/usr/bin/env bash
# Proves a registry image upgrades a database an older one made (CI runs it; registry#140).
#
#   scripts/upgrade-test.sh <old image> <new image> [<new version>]
#
# Starts <old image> on a fresh Postgres and object store, signs in and pushes a skill and a session through the API, then
# replaces the registry with <new image> on the same database and bucket and checks /health, /v1/meta (the version, when
# given), that the same access token still reads both, and that the database recorded the bucket as its own (registry#274). Last, it records a migration the new image does
# not know and checks the new image refuses to start on that database and changes nothing.
#
# Everything it starts is named after PREFIX (default upgrade-test) and removed at the end. The registry
# listens on 127.0.0.1:PORT (default 7443). Needs docker, curl, jq and openssl.
set -euo pipefail

old_image="${1:?usage: $0 <old image> <new image> [<new version>]}"
new_image="${2:?usage: $0 <old image> <new image> [<new version>]}"
new_version="${3:-}"
prefix="${PREFIX:-upgrade-test}"
port="${PORT:-7443}"
base="http://127.0.0.1:$port"
network="$prefix-net" postgres="$prefix-postgres" objectstore="$prefix-objectstore" registry="$prefix-registry"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"

cleanup() {
  docker rm -f -v "$registry" "$objectstore" "$postgres" >/dev/null 2>&1 || true
  docker network rm "$network" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

step() { printf '\n== %s\n' "$*"; }
fail() { printf 'FAIL: %s\n' "$*" >&2; docker logs --tail 40 "$registry" 2>&1 | sed 's/^/  | /' >&2 || true; exit 1; }
psql_registry() { docker exec "$postgres" psql -qtA -v ON_ERROR_STOP=1 -U registry -d registry -c "$1"; }

# Token keys from files, so an access token the old image issued is valid on the new one, as on a real server.
bash "$here/generate-token-certificates.sh" --mode 644 "$work/token-certs" >/dev/null

start_registry() {
  docker run -d --name "$registry" --network "$network" -p "127.0.0.1:$port:8080" \
    -e ASPNETCORE_ENVIRONMENT=Development \
    -e "ConnectionStrings__registrydb=Host=$postgres;Database=registry;Username=registry;Password=upgrade;GSS Encryption Mode=Disable" \
    -e "ObjectStore__ServiceUrl=http://$objectstore:9000" -e ObjectStore__AccessKey=upgrade-access -e ObjectStore__SecretKey=upgrade-secret \
    -e OpenIddict__SigningCertificate__Path=/token-certs/signing.pfx \
    -e OpenIddict__EncryptionCertificate__Path=/token-certs/encryption.pfx \
    --env-file "$work/token-certs/passwords.env" \
    -v "$work/token-certs:/token-certs:ro" \
    "$1" >/dev/null
}

wait_healthy() {
  timeout 180 bash -c "until curl -s '$base/health' | grep -q Healthy; do sleep 2; done" || fail "$1 never answered /health Healthy."
}

# The CLI's sign-in: /connect/authorize with PKCE and the Development sign-in, then the code for a token.
sign_in() {
  local verifier challenge url code jar="$work/cookies"
  verifier="$(openssl rand -hex 32)"
  challenge="$(printf '%s' "$verifier" | openssl dgst -sha256 -binary | openssl base64 -A | tr '+/' '-_' | tr -d '=')"
  url="$base/connect/authorize?response_type=code&client_id=protostar-cli&redirect_uri=http%3A%2F%2F127.0.0.1%2Fcallback"
  url+="&scope=openid%20profile%20registry&state=upgrade&code_challenge=$challenge&code_challenge_method=S256&identity_provider=dev"
  for _ in 1 2 3 4 5 6; do
    url="$(curl -s -o /dev/null -c "$jar" -b "$jar" -w '%{redirect_url}' "$url")"
    [[ "$url" == http://127.0.0.1/callback* ]] && break
    [[ -n "$url" ]] || fail "the sign-in stopped without reaching the callback."
  done
  code="$(sed -n 's/.*[?&]code=\([^&]*\).*/\1/p' <<<"$url")"
  [[ -n "$code" ]] || fail "the sign-in returned no code: $url"
  curl -sf "$base/connect/token" -d grant_type=authorization_code -d client_id=protostar-cli -d "code=$code" \
    --data-urlencode redirect_uri=http://127.0.0.1/callback -d "code_verifier=$verifier" | jq -er .access_token
}

step "Start Postgres and the object store"
docker network create "$network" >/dev/null
docker run -d --name "$postgres" --network "$network" \
  -e POSTGRES_USER=registry -e POSTGRES_PASSWORD=upgrade -e POSTGRES_DB=registry postgres:18 >/dev/null
docker run -d --name "$objectstore" --network "$network" \
  -e RUSTFS_ACCESS_KEY=upgrade-access -e RUSTFS_SECRET_KEY=upgrade-secret rustfs/rustfs:1.0.5 >/dev/null

step "Start the old image, $old_image, and store a skill"
start_registry "$old_image"
wait_healthy "$old_image"
curl -s "$base/v1/meta"; echo
token="$(sign_in)"
marker="upgrade-probe-$(openssl rand -hex 8)"
printf -- '---\nname: upgrade-probe\ndescription: Stored by the old image.\n---\n%s\n' "$marker" > "$work/SKILL.md"
curl -sf -H "Authorization: Bearer $token" -F "file=@$work/SKILL.md;filename=SKILL.md" "$base/v1/skills" >/dev/null ||
  fail "the old image did not take the skill."
session="$(cat /proc/sys/kernel/random/uuid)" machine="$(cat /proc/sys/kernel/random/uuid)"
printf '{"type":"user","sessionId":"%s","message":{"role":"user","content":"%s"}}\n' "$session" "$marker" > "$work/session.jsonl"
auth=(-H "Authorization: Bearer $token")
curl -sf "${auth[@]}" -X PUT --json '{"name":"upgrade","operatingSystem":"linux"}' "$base/v1/machines/$machine" >/dev/null &&
  curl -sf "${auth[@]}" -X PUT --json "{\"kind\":\"session\",\"machineId\":\"$machine\",\"sourcePath\":\"/tmp/$session.jsonl\"}" \
    "$base/v1/transcripts/claude-code/$session" >/dev/null &&
  curl -sf "${auth[@]}" -H "Content-Type: application/octet-stream" --data-binary "@$work/session.jsonl" \
    "$base/v1/transcripts/claude-code/$session/content?revision=1&offset=0&machineId=$machine" >/dev/null ||
  fail "the old image did not take the session."
old_migrations="$(psql_registry 'SELECT count(*) FROM "__EFMigrationsHistory"')"
echo "Stored skill upgrade-probe ($marker); the database has $old_migrations migrations."

step "Replace it with the new image, $new_image, on the same database"
docker rm -f "$registry" >/dev/null
start_registry "$new_image"
wait_healthy "$new_image"
meta="$(curl -s "$base/v1/meta")"
echo "$meta"
if [[ -n "$new_version" ]]; then
  jq -e --arg v "$new_version" '.version == $v' <<<"$meta" >/dev/null || fail "/v1/meta does not say version $new_version."
fi
new_migrations="$(psql_registry 'SELECT count(*) FROM "__EFMigrationsHistory"')"
echo "The database has $new_migrations migrations (was $old_migrations)."
curl -sf -H "Authorization: Bearer $token" "$base/v1/skills/upgrade-probe/files" |
  jq -er '.files[] | select(.path == "SKILL.md") | .content' | base64 -d | grep -q "$marker" ||
  fail "the new image did not return the skill the old one stored, with the old image's token."
curl -sf "${auth[@]}" "$base/v1/transcripts/claude-code/$session/content" | grep -q "$marker" ||
  fail "the new image did not return the session the old one stored."
[[ "$(psql_registry "SELECT \"Provider\" FROM \"ObjectStoreFolders\" WHERE \"MarkedAt\" IS NOT NULL")" == s3 ]] ||
  fail "the new image did not record the old one's bucket as this database's."
echo "The new image returns the skill and the session, to the token the old image issued, and knows its bucket."

step "Record a migration the new image does not know, and start it again"
docker rm -f "$registry" >/dev/null
psql_registry "INSERT INTO \"__EFMigrationsHistory\" VALUES ('29991231000000_FromANewerRelease', '10.0.0')"
before="$(psql_registry 'SELECT count(*) FROM "__EFMigrationsHistory"'):$(psql_registry 'SELECT count(*) FROM information_schema.tables WHERE table_schema = '"'public'"):$(psql_registry 'SELECT count(*) FROM "SkillVersions"')"
timeout 120 docker run --name "$registry" --network "$network" \
  -e ASPNETCORE_ENVIRONMENT=Development \
  -e "ConnectionStrings__registrydb=Host=$postgres;Database=registry;Username=registry;Password=upgrade;GSS Encryption Mode=Disable" \
  -e "ObjectStore__ServiceUrl=http://$objectstore:9000" -e ObjectStore__AccessKey=upgrade-access -e ObjectStore__SecretKey=upgrade-secret \
  "$new_image" > "$work/refusal.log" 2>&1 && status=0 || status=$?
grep -v '^[[:space:]]*$' "$work/refusal.log" | tail -n 5
[[ "$status" -ne 124 ]] || fail "the new image was still running after 120 seconds on a database with a migration it does not know."
[[ "$status" -ne 0 ]] || fail "the new image started on a database with a migration it does not know."
grep -q 29991231000000_FromANewerRelease "$work/refusal.log" || fail "the refusal does not name the unknown migration."
after="$(psql_registry 'SELECT count(*) FROM "__EFMigrationsHistory"'):$(psql_registry 'SELECT count(*) FROM information_schema.tables WHERE table_schema = '"'public'"):$(psql_registry 'SELECT count(*) FROM "SkillVersions"')"
[[ "$before" == "$after" ]] || fail "the refused start changed the database ($before became $after)."
echo "It exited $status, named the migration, and left the database as it was ($after)."

printf '\nPASS: %s upgrades a database %s made, and refuses one a newer build made.\n' "$new_image" "$old_image"
