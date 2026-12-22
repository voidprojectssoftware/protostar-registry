#!/usr/bin/env bash
# Generates the two PFX files the registry signs and encrypts its OAuth tokens with in production
# (docs/deploy/production.md). Run once per deployment and keep the output: replacing either file signs
# every user out.
#
#   scripts/generate-token-certificates.sh [--mode MODE] [--owner UID] <output-dir>
#
# Writes <output-dir>/signing.pfx, encryption.pfx and passwords.env (the two random passwords, as the
# OpenIddict__*__Password variables). Needs openssl. Refuses to overwrite existing files.
#
# The registry's container runs as UID 1654 and must read the .pfx files, which are written mode 600 and
# owned by you unless you say otherwise:
#   --mode 644    readable by every user; fine because each file is encrypted with its password
#   --owner 1654  owned by the container's user alone (changing a file's owner needs root, so run with sudo)
# The options apply to the .pfx files only; passwords.env stays mode 600.
set -euo pipefail

usage="usage: $0 [--mode MODE] [--owner UID] <output-dir>"
mode=600
owner=""
out=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --mode) mode="${2:?$usage}"; shift 2 ;;
    --owner) owner="${2:?$usage}"; shift 2 ;;
    -h|--help) echo "$usage"; exit 0 ;;
    -*) echo "unknown option $1; $usage" >&2; exit 2 ;;
    *) [[ -z "$out" ]] || { echo "$usage" >&2; exit 2; }; out="$1"; shift ;;
  esac
done
[[ -n "$out" ]] || { echo "$usage" >&2; exit 2; }
[[ "$mode" =~ ^[0-7]{3,4}$ ]] || { echo "--mode takes an octal mode such as 644, not '$mode'." >&2; exit 2; }
[[ -z "$owner" || "$owner" =~ ^[0-9]+$ ]] || { echo "--owner takes a numeric UID such as 1654, not '$owner'." >&2; exit 2; }
if [[ -n "$owner" && "$(id -u)" != 0 && "$owner" != "$(id -u)" ]]; then
  echo "--owner $owner needs root to change the files' owner; run this with sudo, or use --mode 644." >&2
  exit 2
fi

mkdir -p "$out"
for f in signing.pfx encryption.pfx passwords.env; do
  if [[ -e "$out/$f" ]]; then
    echo "$out/$f already exists; not overwriting it (replacing a key signs every user out)." >&2
    exit 1
  fi
done

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
umask 077

# make <name> <key usage> <password>: a self-signed RSA 3072 certificate valid for ten years. OpenIddict
# only uses the key pair; nobody validates the chain, so self-signed is correct here. The key usage must
# match the role, or OpenIddict refuses the certificate.
make() {
  local name="$1" usage="$2" password="$3"
  openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 -nodes \
    -subj "/CN=protostar-registry token ${name}" \
    -addext "keyUsage=critical,${usage}" \
    -keyout "$work/$name.key" -out "$work/$name.crt" 2>/dev/null
  # From the environment, not an argument: other users of the machine can read a process's arguments.
  PFX_PASSWORD="$password" openssl pkcs12 -export -inkey "$work/$name.key" -in "$work/$name.crt" \
    -passout env:PFX_PASSWORD -out "$out/$name.pfx"
}

signing_password="$(openssl rand -hex 24)"
encryption_password="$(openssl rand -hex 24)"
make signing digitalSignature "$signing_password"
make encryption keyEncipherment "$encryption_password"

cat > "$out/passwords.env" <<ENV
OpenIddict__SigningCertificate__Password=${signing_password}
OpenIddict__EncryptionCertificate__Password=${encryption_password}
ENV

chmod "$mode" "$out/signing.pfx" "$out/encryption.pfx"
[[ -z "$owner" ]] || chown "$owner" "$out/signing.pfx" "$out/encryption.pfx"
# Under sudo, give passwords.env back to the user who ran it, so it stays readable without root.
[[ -z "${SUDO_UID:-}" ]] || chown "$SUDO_UID" "$out/passwords.env"

echo "Wrote $out/signing.pfx, $out/encryption.pfx and $out/passwords.env."
echo "The .pfx files are mode $mode, owned by UID $(stat -c %u "$out/signing.pfx" 2>/dev/null || stat -f %u "$out/signing.pfx")."
echo "passwords.env is mode 600, owned by UID ${SUDO_UID:-$(id -u)}."
if [[ -z "$owner" && "$mode" == 600 ]]; then
  echo "The registry's container runs as UID 1654 and cannot read the .pfx files as they are. Either"
  echo "  chmod 644 $out/*.pfx        (or pass --mode 644 next time)"
  echo "  sudo chown 1654 $out/*.pfx  (or run with sudo and --owner 1654)"
fi
